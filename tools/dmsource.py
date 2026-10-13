"""DataManager source protocol (SPEC.md 5.0-5.2), standard library only.

Used by the ParaView plugin, and as a command-line tool that streams an
existing ABR media project (KeyData/*.tstep|.json + .bin) into a DataManager
as live batches:

    python3 dmsource.py --project GDA/live --from-abr path/to/GDA/series

Library use:

    src = DMSource('127.0.0.1', 9010, 'Org/Project', peer_name='ParaView')
    src.begin(time)
    src.item('KeyData/contour', meta_dict, data_bytes)
    src.remove('KeyData/old')
    src.end()            # waits for BATCH_STORED
    src.close()
"""

import argparse
import glob
import json
import os
import re
import socket
import struct
import sys
import time

MAGIC = 0x52474D44
HELLO, WELCOME, REJECT, ERROR, PING, PONG = 1, 2, 3, 4, 5, 6
SRC_BATCH_BEGIN, SRC_ITEM, SRC_REMOVE, SRC_BATCH_END, BATCH_STORED = 10, 11, 12, 13, 14
ROLE_SOURCE = 1


class DMError(Exception):
    pass


def _str(s):
    b = s.encode('utf-8')
    return struct.pack('<I', len(b)) + b


class DMSource:
    def __init__(self, host, port, project, peer_name='dmsource', token='', timeout=10.0):
        self.sock = socket.create_connection((host, port), timeout=timeout)
        self.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self.sock.settimeout(None)
        self.seq = 0
        hello = (struct.pack('<HHBI', 1, 0, ROLE_SOURCE, 0) + _str(peer_name) + _str(project)
                 + _str(token))
        self._send(HELLO, hello)
        mtype, payload = self._recv()
        if mtype == REJECT:
            code = struct.unpack_from('<H', payload)[0]
            raise DMError('rejected (%d): %s' % (code, self._read_str(payload, 2)[0]))
        if mtype != WELCOME:
            raise DMError('unexpected reply type %d' % mtype)

    # -- framing --
    def _send(self, mtype, payload=b''):
        self.sock.sendall(struct.pack('<IHHQ', MAGIC, mtype, 0, len(payload)))
        if payload:
            self.sock.sendall(payload)

    def _recv_exact(self, n):
        buf = bytearray()
        while len(buf) < n:
            chunk = self.sock.recv(n - len(buf))
            if not chunk:
                raise DMError('connection closed')
            buf += chunk
        return bytes(buf)

    def _recv(self):
        magic, mtype, flags, length = struct.unpack('<IHHQ', self._recv_exact(16))
        if magic != MAGIC:
            raise DMError('bad magic')
        return mtype, self._recv_exact(length) if length else b''

    @staticmethod
    def _read_str(payload, off):
        n = struct.unpack_from('<I', payload, off)[0]
        return payload[off + 4:off + 4 + n].decode('utf-8'), off + 4 + n

    # -- batches --
    def begin(self, t):
        self.seq += 1
        self._send(SRC_BATCH_BEGIN, struct.pack('<Qd', self.seq, float(t)))

    def item(self, key, meta, data):
        if isinstance(meta, dict):
            meta = json.dumps(meta, separators=(',', ':'))
        mb = meta.encode('utf-8')
        data = bytes(data)
        self._send(SRC_ITEM, _str(key) + struct.pack('<I', len(mb)) + mb
                   + struct.pack('<Q', len(data)) + data)

    def remove(self, key):
        self._send(SRC_REMOVE, _str(key))

    def end(self):
        """Ends the batch and waits until the DataManager has stored it."""
        self._send(SRC_BATCH_END, struct.pack('<Q', self.seq))
        while True:
            mtype, payload = self._recv()
            if mtype == BATCH_STORED:
                seq, status = struct.unpack_from('<QH', payload)
                if status != 0:
                    raise DMError('batch %d not stored: %s' % (seq, self._read_str(payload, 10)[0]))
                if seq == self.seq:
                    return
            elif mtype == ERROR:
                code = struct.unpack_from('<H', payload)[0]
                print('DataManager error %d: %s' % (code, self._read_str(payload, 2)[0]),
                      file=sys.stderr)

    def close(self):
        try:
            self.sock.close()
        except OSError:
            pass


# ---------------------------------------------------------------- ABR import

_TSTEP = re.compile(r'^(.*?)-(-?[0-9]+(?:\.[0-9]+)?)$')


def read_abr_project(project_dir):
    """Returns {time: [(key, meta_str, data_bytes), ...]} for an ABR media
    project, one entry per version (static items at time 0)."""
    by_time = {}
    for type_dir in sorted(glob.glob(os.path.join(project_dir, '*'))):
        if not os.path.isdir(type_dir) or os.path.basename(type_dir).startswith('.'):
            continue
        type_name = os.path.basename(type_dir)
        timed = set()
        for path in sorted(glob.glob(os.path.join(type_dir, '*.tstep'))):
            stem = os.path.basename(path)[:-6]
            m = _TSTEP.match(stem)
            if not m:
                continue
            meta = json.load(open(path))
            if meta.get('dm_absent'):
                continue
            t = meta.pop('dm_time', float(m.group(2)))
            meta.pop('dm_hash', None)
            data = open(path[:-6] + '.bin', 'rb').read()
            by_time.setdefault(t, []).append(('%s/%s' % (type_name, m.group(1)), meta, data))
            timed.add(m.group(1))
        for path in sorted(glob.glob(os.path.join(type_dir, '*.json'))):
            name = os.path.basename(path)[:-5]
            if name in timed or not os.path.exists(path[:-5] + '.bin'):
                continue
            meta = json.load(open(path))
            data = open(path[:-5] + '.bin', 'rb').read()
            by_time.setdefault(0.0, []).append(('%s/%s' % (type_name, name), meta, data))
    return by_time


def main():
    ap = argparse.ArgumentParser(description='Stream an ABR media project into a DataManager.')
    ap.add_argument('--host', default='127.0.0.1')
    ap.add_argument('--port', type=int, default=9010)
    ap.add_argument('--project', required=True, help='project name to write, e.g. GDA/live')
    ap.add_argument('--from-abr', required=True, help='ABR project dir (contains KeyData/)')
    ap.add_argument('--delay', type=float, default=0.0, help='seconds between batches')
    args = ap.parse_args()

    by_time = read_abr_project(args.from_abr)
    src = DMSource(args.host, args.port, args.project, peer_name='dmsource.py')
    total = 0
    t0 = time.time()
    for t in sorted(by_time):
        src.begin(t)
        for key, meta, data in by_time[t]:
            src.item(key, meta, data)
            total += len(data)
        src.end()
        print('stored t=%g (%d items)' % (t, len(by_time[t])))
        if args.delay:
            time.sleep(args.delay)
    src.close()
    print('sent %d batches, %d bytes in %.2fs' % (len(by_time), total, time.time() - t0))


if __name__ == '__main__':
    main()
