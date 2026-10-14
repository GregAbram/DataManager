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
it is in the VisAsset folder. Configured in abr_server.cfg:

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
import threading
import time

from .DMLink import DMSource, DMError, ROLE_CONTROL, bundle_dir

logger = logging.getLogger('django.server')

_UUID = re.compile(r'[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}')


def referenced_visassets(state_json, visasset_dir):
    """UUIDs in the state that name a VisAsset folder in visasset_dir."""
    found = []
    for u in dict.fromkeys(_UUID.findall(state_json)):
        if os.path.isdir(os.path.join(visasset_dir, u)):
            found.append(u)
    return found


class DMPublisher:
    RETRY_SECONDS = 2.0

    def __init__(self, host, port, project, visasset_dir):
        self.host, self.port, self.project = host, int(port), project
        self.visasset_dir = str(visasset_dir)
        self._latest = None
        self._cond = threading.Condition()
        self._stopping = False
        self._thread = threading.Thread(target=self._run, name='DataManager publisher', daemon=True)
        self._thread.start()

    def publish(self, state):
        """Queues `state` (a dict) to be sent; only the latest queued state is sent."""
        text = json.dumps(state, separators=(',', ':'))
        with self._cond:
            self._latest = text
            self._cond.notify()

    def stop(self):
        with self._cond:
            self._stopping = True
            self._cond.notify()
        self._thread.join(5)

    def _run(self):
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


def start_from_settings(settings):
    """Creates the publisher if [DataManager] is enabled in abr_server.cfg."""
    global _publisher
    dm = getattr(settings, 'DATAMANAGER', None)
    if not dm or not dm.get('enabled'):
        return None
    _publisher = DMPublisher(dm['host'], dm['port'], dm['project'], settings.VISASSET_PATH)
    logger.info('DataManager: publishing state to %s:%s, project %s', dm['host'], dm['port'], dm['project'])
    return _publisher


def publish(state):
    if _publisher is not None:
        _publisher.publish(state)
