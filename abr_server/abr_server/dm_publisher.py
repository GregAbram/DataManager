# Copyright (C) 2026, University of Texas at Austin
# Authors: Greg Abram <gda@tacc.utexas.edu>

# This program is free software: you can redistribute it and/or modify
# it under the terms of the GNU General Public License as published by
# the Free Software Foundation, either version 3 of the License, or
# (at your option) any later version.

# This program is distributed in the hope that it will be useful,
# but WITHOUT ANY WARRANTY; without even the implied warranty of
# MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
# GNU General Public License for more details.

# You should have received a copy of the GNU General Public License
# along with this program.  If not, see <https://www.gnu.org/licenses/>.

"""Publishes the ABR state, and the VisAssets it uses, to a DataManager.

The DataManager (see SPEC.md in its repository) keeps them with the project
as the untimed items `State/abr` and `VisAsset/<uuid>`, and forwards them to
every ABR client of the project, so recordings carry their appearance.

Publishing runs on its own thread and always sends the latest state, so a
burst of edits costs one send and the web server never waits on it. Each
VisAsset the state names is sent once per connection, before the state, if
it is in the VisAsset folder.

The project's stored state comes first: the thread sends nothing until it has
read `State/abr` (retrying while the DataManager is unreachable) and the owner
of the state has taken it, so a restarted server cannot replace the project's
state with its own empty one. Configured in abr_server.cfg:

    [DataManager]
    enabled = true
    host = 127.0.0.1
    port = 9010
    project = GDA/series
"""

import json
import logging
import os
import re
import struct
import threading
import time

from .DMLink import DMSource, DMError, ROLE_CLIENT, ROLE_CONTROL, bundle_dir

logger = logging.getLogger('django.server')

_UUID = re.compile(r'[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}')

STATE_KEY = 'State/abr'
MANIFEST, ITEM, BATCH_END = 21, 22, 23    # DM -> client (SPEC.md 5.3)
HASH_SIZE = 16


def referenced_visassets(state_json, visasset_dir):
    """UUIDs in the state that name a VisAsset folder in visasset_dir."""
    found = []
    for u in dict.fromkeys(_UUID.findall(state_json)):
        if os.path.isdir(os.path.join(visasset_dir, u)):
            found.append(u)
    return found


def read_state(host, port, project, timeout=5.0):
    """The bytes of the project's State/abr, or None if it has none.

    Raises OSError or DMError when that cannot be determined. Connects as a
    client, because control connections get no batches. Only the first batch
    is read, and only up to State/abr: items come in increasing size, so a
    small state arrives before the project's large KeyData.
    """
    try:
        src = DMSource(host, port, project, peer_name='abr_server', role=ROLE_CLIENT, timeout=timeout)
    except DMError as e:
        if 'no such project' in str(e):
            return None
        raise
    try:
        src.sock.settimeout(timeout)
        while True:
            mtype, payload = src._recv()   # other messages (e.g. playback state) are skipped
            if mtype == MANIFEST:
                count = struct.unpack_from('<I', payload)[0]
                off, keys = 4, set()
                for _ in range(count):
                    key, off = src._read_str(payload, off)
                    off += HASH_SIZE
                    keys.add(key)
                if STATE_KEY not in keys:
                    return None
            elif mtype == ITEM:
                key, off = src._read_str(payload, 0)
                if key == STATE_KEY:
                    off += HASH_SIZE
                    off += 4 + struct.unpack_from('<I', payload, off)[0]
                    size = struct.unpack_from('<Q', payload, off)[0]
                    return payload[off + 8:off + 8 + size]
            elif mtype == BATCH_END:
                # Listed but not sent: the DataManager could not read it.
                raise DMError('%s is in the project but was not sent' % STATE_KEY)
    finally:
        src.close()


class DMPublisher:
    RETRY_SECONDS = 2.0

    def __init__(self, host, port, project, visasset_dir, on_stored_state=None):
        """on_stored_state(bytes) is called on the publisher's thread with the
        project's stored state. It returns False if it cannot use it; nothing
        is published then, because that would replace the stored state."""
        self.host, self.port, self.project = host, int(port), project
        self.visasset_dir = str(visasset_dir)
        self._on_stored_state = on_stored_state
        self._latest = None
        self._cond = threading.Condition()
        self._stopping = False
        self._held = False
        self._first_read_done = threading.Event()
        self._thread = threading.Thread(target=self._run, name='DataManager publisher', daemon=True)

    def start(self):
        self._thread.start()

    def wait_for_first_read(self, seconds):
        """Waits until the first attempt to read the stored state has finished."""
        return self._first_read_done.wait(seconds)

    def publish(self, state):
        """Queues `state` (a dict) to be sent; only the latest queued state is sent."""
        if self._held:
            logger.warning('DataManager: not publishing, the state stored in project %s could not be used', self.project)
            return
        text = json.dumps(state, separators=(',', ':'))
        with self._cond:
            self._latest = text
            self._cond.notify()

    def discard_queued(self):
        """Forgets a queued state that has not been sent."""
        with self._cond:
            self._latest = None

    def stop(self):
        with self._cond:
            self._stopping = True
            self._cond.notify()
        self._thread.join(5)

    def _read_stored_state(self):
        """Blocks until the project's stored state, if any, has been handed over."""
        warned = False
        while not self._stopping:
            try:
                data = read_state(self.host, self.port, self.project)
            except (OSError, DMError) as e:
                if not warned:
                    logger.warning('DataManager: cannot read the state of project %s (%s); '
                                   'retrying, and publishing nothing until then', self.project, e)
                    warned = True
                self._first_read_done.set()
                time.sleep(self.RETRY_SECONDS)
                continue
            if data is not None and self._on_stored_state is not None:
                if self._on_stored_state(data) is False:
                    self._held = True
                    self.discard_queued()
            self._first_read_done.set()
            return

    def _run(self):
        self._read_stored_state()
        src = None
        sent_visassets = set()
        while True:
            with self._cond:
                while self._latest is None and not self._stopping:
                    self._cond.wait()
                if self._stopping:
                    break
                text, self._latest = self._latest, None
            try:
                if src is None:
                    src = DMSource(self.host, self.port, self.project, peer_name='abr_server',
                                   role=ROLE_CONTROL, timeout=5.0)
                    sent_visassets = set()
                    logger.info('DataManager: connected to %s:%d, project %s', self.host, self.port, self.project)
                for u in referenced_visassets(text, self.visasset_dir):
                    if u not in sent_visassets:
                        src.put('VisAsset/' + u, {'uuid': u}, bundle_dir(os.path.join(self.visasset_dir, u)))
                        sent_visassets.add(u)
                src.put('State/abr', {}, text.encode('utf-8'))
            except (OSError, DMError) as e:
                logger.warning('DataManager: cannot publish state (%s); retrying', e)
                if src is not None:
                    src.close()
                    src = None
                with self._cond:
                    if self._latest is None:
                        self._latest = text   # retry this state unless a newer one arrived
                time.sleep(self.RETRY_SECONDS)
        if src is not None:
            src.close()


_publisher = None

# How long the web server's startup waits for the stored state. If it takes
# longer the state is applied when it arrives.
STARTUP_WAIT_SECONDS = 10.0


def start_from_settings(settings, on_stored_state=None):
    """Creates the publisher if [DataManager] is enabled in abr_server.cfg, and
    gives the stored state a chance to arrive before returning."""
    global _publisher
    dm = getattr(settings, 'DATAMANAGER', None)
    if not dm or not dm.get('enabled'):
        return None
    _publisher = DMPublisher(dm['host'], dm['port'], dm['project'], settings.VISASSET_PATH, on_stored_state)
    _publisher.start()
    logger.info('DataManager: publishing state to %s:%s, project %s', dm['host'], dm['port'], dm['project'])
    _publisher.wait_for_first_read(STARTUP_WAIT_SECONDS)
    return _publisher


def publish(state):
    if _publisher is not None:
        _publisher.publish(state)


def discard_queued():
    if _publisher is not None:
        _publisher.discard_queued()
