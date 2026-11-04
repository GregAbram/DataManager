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

"""abr_server's link to a DataManager's states (SPEC.md 14.3 in its repository).

abr_server follows the DataManager's current state. A state is a JSON object
stored by name in the DataManager:

    {"data": ["Org/Project/*", ...], "abr": {...the ABR state...}}

The state's `abr` part is what abr_server edits. When the current state
changes, or someone else saves it, abr_server loads its `abr` part.

Nothing reaches apps until the state has a name: Save As stores the edited
state under a name and makes it current. After that every edit is saved to
that name and goes live. Save As again makes a copy, which becomes current.

Saving runs on its own thread and always sends the latest state, so a burst
of edits costs one save and the web server never waits on it. Each VisAsset
the state names is written once per connection, before the state, if it is in
the VisAsset folder; VisAssets are stored for every state.

Nothing is saved until the current state has been read, so a restarted server
cannot replace a state with its own empty one. Configured in abr_server.cfg:

    [DataManager]
    enabled = true
    host = 127.0.0.1
    port = 9010
"""

import json
import logging
import os
import re
import struct
import threading
import time

from .DMLink import (DMSource, DMError, ROLE_CONTROL, bundle_dir, check_state_name, _str,
                     PUT, PUT_STORED, STATE, STATE_LIST, TIME_RANGE, SAVE_STATE, SET_CURRENT_STATE,
                     DELETE_STATE, LIST_STATES, GET_TIME_RANGE)

logger = logging.getLogger('django.server')

_UUID = re.compile(r'[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}')
_KEYDATA = re.compile(r'^([^/]+/[^/]+)/KeyData/.+')

REPLY_SECONDS = 10.0


def referenced_visassets(state_json, visasset_dir):
    """UUIDs in the state that name a VisAsset folder in visasset_dir."""
    found = []
    for u in dict.fromkeys(_UUID.findall(state_json)):
        if os.path.isdir(os.path.join(visasset_dir, u)):
            found.append(u)
    return found


def referenced_projects(abr_state):
    """Projects ('Org/Project') whose KeyData an ABR state names."""
    found = []

    def walk(v):
        if isinstance(v, dict):
            for x in v.values():
                walk(x)
        elif isinstance(v, list):
            for x in v:
                walk(x)
        elif isinstance(v, str):
            m = _KEYDATA.match(v)
            if m and m.group(1) not in found:
                found.append(m.group(1))
    walk(abr_state)
    return found


def data_projects(data):
    """Projects named by a state's `data` list."""
    found = []
    for d in data or []:
        if isinstance(d, str):
            m = re.match(r'^([^/]+/[^/]+)/', d)
            if m and m.group(1) not in found:
                found.append(m.group(1))
    return found


class _Reply:
    def __init__(self):
        self.event = threading.Event()
        self.value = None


class DMStateLink:
    """One control connection to a DataManager, following its current state."""
    RETRY_SECONDS = 2.0

    def __init__(self, host, port, visasset_dir, on_state=None):
        """on_state(name, abr_dict_or_None) is called on the link's reader
        thread when the current state, or its content, changes other than by
        this link's own saves. It returns False if it cannot use the state;
        nothing is saved then, because that would replace it."""
        self.host, self.port = host, int(port)
        self.visasset_dir = str(visasset_dir)
        self._on_state = on_state
        self.name = ''            # the current state ('' until one is saved)
        self.data = []            # its `data` list
        self.warning = ''         # time ranges that don't overlap, if any
        self.connected = False
        self._held = False        # the current state could not be used: save nothing to it
        self._saved_text = None   # the last `abr` this link saved or loaded, as JSON
        self._latest = None       # the latest edited state not yet saved
        self._cond = threading.Condition()
        self._stopping = False
        self._first_state = threading.Event()
        self._src = None
        self._send_lock = threading.Lock()
        self._request_lock = threading.Lock()
        self._replies = {}
        self._state_list = None
        self._sent_visassets = set()
        self._reader = threading.Thread(target=self._read_loop, name='DataManager states', daemon=True)
        self._writer = threading.Thread(target=self._write_loop, name='DataManager saves', daemon=True)

    # ---------------------------------------------------------------- lifecycle

    def start(self):
        self._reader.start()
        self._writer.start()

    def wait_for_first_state(self, seconds):
        return self._first_state.wait(seconds)

    def stop(self):
        with self._cond:
            self._stopping = True
            self._cond.notify()
        src = self._src
        if src is not None:
            src.close()
        self._writer.join(5)

    # ---------------------------------------------------------------- connection

    def _read_loop(self):
        warned = False
        while not self._stopping:
            try:
                src = DMSource(self.host, self.port, '', peer_name='abr_server', role=ROLE_CONTROL,
                               timeout=5.0)
            except (OSError, DMError) as e:
                if not warned:
                    logger.warning('DataManager: cannot reach %s:%d (%s); retrying, and saving '
                                   'nothing until then', self.host, self.port, e)
                    warned = True
                self._first_state.set()
                time.sleep(self.RETRY_SECONDS)
                continue
            warned = False
            self._src = src
            self._sent_visassets = set()
            self.connected = True
            logger.info('DataManager: connected to %s:%d', self.host, self.port)
            try:
                while True:
                    mtype, payload = src._recv()
                    self._handle(mtype, payload)
            except (OSError, DMError) as e:
                if not self._stopping:
                    logger.warning('DataManager: connection lost (%s); reconnecting', e)
            self.connected = False
            self._src = None
            src.close()
            with self._request_lock:
                for r in self._replies.values():
                    r.event.set()   # value None: failed
                self._replies.clear()
            time.sleep(self.RETRY_SECONDS)

    def _send(self, mtype, payload):
        src = self._src
        if src is None:
            raise DMError('not connected to the DataManager')
        with self._send_lock:
            src._send(mtype, payload)

    def _request(self, mtype, body):
        """Sends a request with a new id and waits for its reply's payload."""
        with self._request_lock:
            if self._src is None:
                raise DMError('not connected to the DataManager')
            self._src.request_id += 1
            rid = self._src.request_id
            reply = self._replies[rid] = _Reply()
        try:
            self._send(mtype, struct.pack('<Q', rid) + body)
            if not reply.event.wait(REPLY_SECONDS) or reply.value is None:
                raise DMError('no reply from the DataManager')
            return reply.value
        finally:
            with self._request_lock:
                self._replies.pop(rid, None)

    def _status(self, mtype, body):
        """Sends a request answered by PUT_STORED; raises DMError if refused."""
        payload = self._request(mtype, body)
        status = struct.unpack_from('<H', payload, 8)[0]
        if status != 0:
            raise DMError(DMSource._read_str(payload, 10)[0])

    def _handle(self, mtype, payload):
        if mtype in (PUT_STORED, TIME_RANGE):
            rid = struct.unpack_from('<Q', payload)[0]
            with self._request_lock:
                r = self._replies.get(rid)
            if r is not None:
                r.value = payload
                r.event.set()
        elif mtype == STATE_LIST:
            current, off = DMSource._read_str(payload, 0)
            n = struct.unpack_from('<I', payload, off)[0]
            off += 4
            names = []
            for _ in range(n):
                s, off = DMSource._read_str(payload, off)
                names.append(s)
            r = self._state_list
            if r is not None:
                r.value = (current, names)
                r.event.set()
        elif mtype == STATE:
            name, off = DMSource._read_str(payload, 0)
            text, _ = DMSource._read_str(payload, off)
            self._on_state_message(name, text)

    def _on_state_message(self, name, text):
        doc = None
        if text:
            try:
                doc = json.loads(text)
            except ValueError:
                logger.error('DataManager: state %s is not valid JSON; ignoring it', name)
        if not isinstance(doc, dict):
            doc = {}
        abr = doc.get('abr') if isinstance(doc.get('abr'), dict) else None
        abr_text = json.dumps(abr, sort_keys=True) if abr is not None else None
        changed_name = name != self.name
        self.name = name
        self.data = doc.get('data') if isinstance(doc.get('data'), list) else []
        if changed_name:
            logger.info('DataManager: current state is %s', name or '(none yet)')
        # Our own save coming back (also Save As making a copy current) changes nothing.
        if abr_text is not None and abr_text == self._saved_text:
            self._first_state.set()
            return
        if name and (changed_name or abr_text is not None):
            self._held = False
            if self._on_state is not None and self._on_state(name, abr) is False:
                self._held = True
                self.discard_queued()
            self._saved_text = abr_text
        self._first_state.set()

    # ---------------------------------------------------------------- saving edits

    def publish(self, abr_state):
        """Queues the edited ABR state to be saved to the current state; only
        the latest queued one is saved. Nothing is saved until there is a
        current state (Save As)."""
        if self._held:
            logger.warning('DataManager: not saving, the state %s could not be used', self.name)
            return
        with self._cond:
            self._latest = abr_state
            self._cond.notify()

    def discard_queued(self):
        with self._cond:
            self._latest = None

    def _put_visassets(self, abr_text):
        for u in referenced_visassets(abr_text, self.visasset_dir):
            if u not in self._sent_visassets:
                path = os.path.join(self.visasset_dir, u)
                self._status_put('VisAsset/' + u, {'uuid': u}, bundle_dir(path))
                self._sent_visassets.add(u)

    def _status_put(self, key, meta, data):
        mb = json.dumps(meta, separators=(',', ':')).encode('utf-8')
        data = bytes(data)
        payload = self._request(PUT, _str(key) + struct.pack('<I', len(mb)) + mb
                                + struct.pack('<Q', len(data)) + data)
        status = struct.unpack_from('<H', payload, 8)[0]
        if status != 0:
            raise DMError(DMSource._read_str(payload, 10)[0])

    def _save(self, name, abr_state, data):
        abr_text = json.dumps(abr_state, sort_keys=True)
        self._put_visassets(abr_text)
        doc = {'data': data, 'abr': abr_state}
        self._saved_text = abr_text   # before the save: its STATE echo may come first
        self._status(SAVE_STATE, _str(name) + _str(json.dumps(doc, separators=(',', ':'))))

    def _write_loop(self):
        self._first_state.wait()
        while True:
            with self._cond:
                while (self._latest is None or not self.name) and not self._stopping:
                    self._cond.wait(1.0)
                if self._stopping:
                    return
                state, self._latest = self._latest, None
            name = self.name
            try:
                self._save(name, state, self._data_for(state))
                self._check_time_ranges(state)
            except (OSError, DMError) as e:
                logger.warning('DataManager: cannot save state %s (%s); retrying', name, e)
                with self._cond:
                    if self._latest is None:
                        self._latest = state   # retry this state unless a newer one arrived
                time.sleep(self.RETRY_SECONDS)

    def _data_for(self, abr_state):
        """The state's data list: kept as it is, or, for a state that has none,
        the projects whose KeyData the ABR state uses."""
        if self.data:
            return self.data
        return [p + '/*' for p in referenced_projects(abr_state)]

    # ---------------------------------------------------------------- states

    def save_as(self, name, abr_state):
        """Saves the edited state under `name` and makes it current. Raises
        ValueError or DMError."""
        check_state_name(name)
        self.discard_queued()
        data = self._data_for(abr_state)
        self._save(name, abr_state, data)
        self.name, self.data, self._held = name, data, False
        self._check_time_ranges(abr_state)

    def open(self, name):
        """Makes `name` the current state; its content arrives as a STATE."""
        self._status(SET_CURRENT_STATE, _str(check_state_name(name)))

    def delete(self, name):
        self._status(DELETE_STATE, _str(check_state_name(name)))

    def list(self):
        """(current state, [state names])."""
        with self._request_lock:
            if self._state_list is not None:
                raise DMError('busy')
            reply = self._state_list = _Reply()
        try:
            self._send(LIST_STATES, b'')
            if not reply.event.wait(REPLY_SECONDS) or reply.value is None:
                raise DMError('no reply from the DataManager')
            return reply.value
        finally:
            self._state_list = None

    def time_range(self, items):
        """(min, max, count) of the entry times of `items`."""
        body = struct.pack('<I', len(items)) + b''.join(_str(i) for i in items)
        payload = self._request(GET_TIME_RANGE, body)
        lo, hi, n = struct.unpack_from('<ddI', payload, 8)
        return lo, hi, n

    def _check_time_ranges(self, abr_state):
        """Warns when the projects a state uses have time ranges that don't
        overlap: they are assumed to share one time frame (SPEC.md 14.2)."""
        projects = referenced_projects(abr_state)
        for p in data_projects(self.data):
            if p not in projects:
                projects.append(p)
        ranges = {}
        for p in projects:
            lo, hi, n = self.time_range([p + '/*'])
            if n:
                ranges[p] = (lo, hi)
        warning = ''
        names = sorted(ranges)
        for i, a in enumerate(names):
            for b in names[i + 1:]:
                (alo, ahi), (blo, bhi) = ranges[a], ranges[b]
                if ahi < blo or bhi < alo:
                    warning = ('%s has times %g to %g and %s has %g to %g: they do not overlap, '
                               'and a state shows its data at one time' % (a, alo, ahi, b, blo, bhi))
        if warning and warning != self.warning:
            logger.warning('DataManager: state %s: %s', self.name, warning)
        self.warning = warning


_link = None

# How long the web server's startup waits for the current state. If it takes
# longer the state is applied when it arrives.
STARTUP_WAIT_SECONDS = 10.0


def start_from_settings(settings, on_state=None):
    """Creates the link if [DataManager] is enabled in abr_server.cfg, and
    gives the current state a chance to arrive before returning."""
    global _link
    dm = getattr(settings, 'DATAMANAGER', None)
    if not dm or not dm.get('enabled'):
        return None
    _link = DMStateLink(dm['host'], dm['port'], settings.VISASSET_PATH, on_state)
    _link.start()
    logger.info('DataManager: following the current state at %s:%s', dm['host'], dm['port'])
    _link.wait_for_first_state(STARTUP_WAIT_SECONDS)
    return _link


def link():
    return _link


def publish(state):
    if _link is not None:
        _link.publish(state)


def discard_queued():
    if _link is not None:
        _link.discard_queued()
