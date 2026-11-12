"""End-to-end test of upstreams and chains of DataManagers (SPEC.md 15.2,
15.2a, step 2 of 15.9). Plain Python.

    python3 tests/test_upstream.py [path/to/dm]

Starts three DataManagers on temporary stores, root <- mid <- leaf, writes
two projects to the root with DMLink's DMSource, and drives a client of the
leaf: data and states come down, time and lists go up, the leaf keeps
serving its cache while the root is down, and loops are refused.
"""
import importlib.util
import os
import queue
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import time

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
DM = sys.argv[1] if len(sys.argv) > 1 else os.path.join(ROOT, 'build', 'dm')
PORTS = {'root': 19340, 'mid': 19341, 'leaf': 19342}
STORES = {n: tempfile.mkdtemp(prefix='upstream_%s_' % n) for n in PORTS}
failures = []

spec = importlib.util.spec_from_file_location('DMLink', os.path.join(ROOT, 'paraview', 'DMLink.py'))
dmlink = importlib.util.module_from_spec(spec)
spec.loader.exec_module(dmlink)

MAGIC = 0x52474D44
HELLO, WELCOME, REJECT = 1, 2, 3
BATCH_BEGIN, MANIFEST, ITEM, BATCH_END, BATCH_ACK, SET_ITEMS, GET_TIME_RANGE, TIME_RANGE = 20, 21, 22, 23, 24, 25, 26, 27
MOVE_TO, SWEEP, TIME_STATE, LIST_STATES, STATE_LIST, STATE, SET_STATE = 32, 39, 40, 44, 45, 46, 48
SAVE_STATE, PUT_STORED, UPSTREAM_STATUS = 42, 17, 50


def check(cond, msg):
    print(('ok   ' if cond else 'FAIL ') + msg, flush=True)
    if not cond:
        failures.append(msg)


def wait_until(pred, seconds=8):
    end = time.time() + seconds
    while time.time() < end:
        if pred():
            return True
        time.sleep(0.02)
    return False


def s(x):
    b = x.encode()
    return struct.pack('<I', len(b)) + b


class Rd:
    def __init__(self, b):
        self.b, self.o = b, 0

    def u8(self):
        self.o += 1
        return self.b[self.o - 1]

    def u32(self):
        self.o += 4
        return struct.unpack_from('<I', self.b, self.o - 4)[0]

    def u64(self):
        self.o += 8
        return struct.unpack_from('<Q', self.b, self.o - 8)[0]

    def f64(self):
        self.o += 8
        return struct.unpack_from('<d', self.b, self.o - 8)[0]

    def str(self):
        n = self.u32()
        self.o += n
        return self.b[self.o - n:self.o].decode()

    def hash(self):
        self.o += 16
        return self.b[self.o - 16:self.o].hex()

    def left(self):
        return len(self.b) - self.o


class Client:
    """A client of one DataManager: acknowledges every batch and keeps what it holds."""

    def __init__(self, port, state=''):
        self.sock = socket.create_connection(('127.0.0.1', port), timeout=10)
        self.lock = threading.Lock()
        self.held = {}            # address -> hash, after the last batch
        self.data = {}            # address -> bytes
        self.batch_time = None
        self.batches = 0
        self.time = None
        self.state = None
        self.status = None        # (state, name)
        self.lists = queue.Queue()
        self.replies = {}
        self.seen = set()         # batch times
        self._send(HELLO, struct.pack('<HHBI', 2, 0, 2, 0) + s('test') + s('') + s('') + s(state))
        threading.Thread(target=self._run, daemon=True).start()

    def _send(self, t, p=b''):
        self.sock.sendall(struct.pack('<IHHQ', MAGIC, t, 0, len(p)) + p)

    def _recv(self, n):
        b = b''
        while len(b) < n:
            c = self.sock.recv(n - len(b))
            if not c:
                raise EOFError
            b += c
        return b

    def _run(self):
        manifest, items = {}, {}
        try:
            while True:
                _, t, _, n = struct.unpack('<IHHQ', self._recv(16))
                r = Rd(self._recv(n))
                if t == STATE:
                    self.state = r.str()
                elif t == TIME_STATE:
                    self.time = r.f64()
                elif t == UPSTREAM_STATUS:
                    st = r.u8()
                    self.status = (st, r.str())
                elif t == STATE_LIST:
                    cur = r.str()
                    names = [r.str() for _ in range(r.u32())]
                    held = [r.u8() for _ in names] if r.left() >= len(names) else None
                    self.lists.put((cur, names, held))
                elif t in (TIME_RANGE, PUT_STORED):
                    self.replies[r.u64()] = r
                elif t == BATCH_BEGIN:
                    bid, bt = r.u64(), r.f64()
                    manifest, items = {}, {}
                elif t == MANIFEST:
                    for _ in range(r.u32()):
                        a = r.str()
                        manifest[a] = r.hash()
                elif t == ITEM:
                    a, h = r.str(), r.hash()
                    r.str()
                    items[a] = r.b[r.o + 8:]
                elif t == BATCH_END:
                    self.seen.add(bt)
                    with self.lock:
                        self.data.update(items)
                        self.held = dict(manifest)
                        self.batch_time = bt
                        self.batches += 1
                    self._send(BATCH_ACK, struct.pack('<QI', bid, 0))
        except (EOFError, OSError):
            pass

    def set_items(self, items):
        self._send(SET_ITEMS, struct.pack('<I', len(items)) + b''.join(s(i) for i in items))

    def move_to(self, t):
        self._send(MOVE_TO, struct.pack('<d', t))

    def sweep(self, t0, t1, n, per_second):
        self._send(SWEEP, struct.pack('<ddIdB', t0, t1, n, per_second, 1))

    def set_state(self, name):
        self._send(SET_STATE, s(name))

    def list_states(self):
        self._send(LIST_STATES)
        return self.lists.get(timeout=5)

    def time_range(self, items, rid=7):
        self._send(GET_TIME_RANGE, struct.pack('<QI', rid, len(items)) + b''.join(s(i) for i in items))
        if not wait_until(lambda: rid in self.replies, 5):
            return None
        r = self.replies.pop(rid)
        r.f64(), r.f64()
        return [r.f64() for _ in range(r.u32())]

    def save_state(self, name, text, rid=9):
        self._send(SAVE_STATE, struct.pack('<Q', rid) + s(name) + s(text))
        if not wait_until(lambda: rid in self.replies, 5):
            return None
        r = self.replies.pop(rid)
        return r.u8() == 0 and r.u8() == 0   # status u16 == 0

    def shows(self, t, key, value):
        with self.lock:
            return self.batch_time == t and self.data.get(key) == value

    def close(self):
        self.sock.close()


procs = {}


def start(name, upstream=None):
    args = [DM, '--store', STORES[name], '--port', str(PORTS[name]), '--no-discovery', '-v']
    if upstream:
        args += ['--upstream', '127.0.0.1:%d' % PORTS[upstream]]
    log = open(os.path.join(STORES[name] + '.log'), 'a')
    procs[name] = subprocess.Popen(args, stderr=log, stdout=log)
    wait_until(lambda: socket.socket().connect_ex(('127.0.0.1', PORTS[name])) == 0, 5)


def stop(name):
    procs[name].terminate()
    procs[name].wait(5)


def log_of(name):
    return open(STORES[name] + '.log').read()


def payload(project, t):
    return ('%s@%g' % (project, t)).encode().ljust(32, b'.')


def write(project, state, times):
    src = dmlink.DMSource('127.0.0.1', PORTS['root'], project, peer_name='test', state=state)
    for t in times:
        src.begin(t)
        src.item('KeyData/a', {'n': 1}, payload(project, t))
        if t == times[0]:
            src.item('Bounds/b', {'n': 1}, b'bounds')
        src.end()
    src.close()


try:
    start('root')
    write('Org/A', 'SA', [0.0, 1.0, 2.0])
    write('Org/B', 'SB', [10.0, 11.0])   # SA stays current: the first state made
    start('mid', 'root')
    start('leaf', 'mid')

    c = Client(PORTS['leaf'])
    check(wait_until(lambda: c.status == (0, '')), 'leaf reports its chain online')
    check(wait_until(lambda: c.state == 'SA'), "leaf's client follows the root's current state, SA")
    c.set_items(['Org/A/*'])
    check(wait_until(lambda: c.shows(2.0, 'Org/A/KeyData/a', payload('Org/A', 2.0))),
          'data comes down the chain at the newest time')
    check(c.held.get('Org/A/Bounds/b') is not None, 'with items in effect from earlier times')

    cur, names, held = c.list_states()
    check(cur == 'SA' and names == ['SA', 'SB'], "leaf lists the root's states (%s, %s)" % (cur, names))
    check(held == [1, 0], 'with what the leaf holds of each (%s)' % held)
    check(c.time_range(['Org/A/*']) == [0.0, 1.0, 2.0], "time ranges come from the root, not the cache")

    root_client = Client(PORTS['root'])
    root_client.set_items(['Org/A/*'])
    c.move_to(0.0)
    check(wait_until(lambda: c.shows(0.0, 'Org/A/KeyData/a', payload('Org/A', 0.0))),
          "a move at the leaf reaches the root's clock and comes back with its data")
    check(wait_until(lambda: root_client.time == 0.0), 'and moves every client of the state at the root')
    c.move_to(1.0)
    check(wait_until(lambda: c.shows(1.0, 'Org/A/KeyData/a', payload('Org/A', 1.0))), 'and again')

    # Play from the bottom of the chain: the root's clock sweeps, paced by
    # every client of the state, the leaf's included.
    root_client.seen.clear()
    c.seen.clear()
    c.sweep(0.0, 2.0, 2, 20.0)
    check(wait_until(lambda: {0.0, 1.0, 2.0} <= c.seen and {0.0, 1.0, 2.0} <= root_client.seen),
          'Play at the leaf sweeps the root and every client sees each time (%s)' % sorted(c.seen))
    c.move_to(1.0)
    check(wait_until(lambda: c.shows(1.0, 'Org/A/KeyData/a', payload('Org/A', 1.0))), 'a move stops it')

    c.set_state('SB')
    c.set_items(['Org/B/*'])
    check(wait_until(lambda: c.state == 'SB'), 'switching to another state at the leaf')
    check(wait_until(lambda: c.shows(11.0, 'Org/B/KeyData/a', payload('Org/B', 11.0))),
          "opens a link for it up the chain and brings its data down")
    c.set_state('')
    c.set_items(['Org/A/*'])
    check(wait_until(lambda: c.state == 'SA' and c.shows(1.0, 'Org/A/KeyData/a', payload('Org/A', 1.0))),
          'and back to the current state')

    check(c.save_state('Copy', '{"data": ["Org/A/*"]}'), 'state edits at the leaf are made at the root')
    check(wait_until(lambda: os.path.exists(os.path.join(STORES['root'], '.states', 'Copy.json'))),
          "the root has the new state")
    check(wait_until(lambda: c.state == 'Copy'), 'and it comes back down as the current state')

    try:
        dmlink.DMSource('127.0.0.1', PORTS['leaf'], 'Org/C', peer_name='test')
        check(False, 'the leaf refuses sources')
    except Exception as e:
        check('caches' in str(e), 'the leaf refuses sources (%s)' % e)

    # The root goes down: the leaf serves its cache and runs the clock itself.
    root_client.close()
    stop('root')
    check(wait_until(lambda: c.status is not None and c.status[0] == 2),
          'with the root down, the leaf reports offline (%s)' % (c.status,))
    check('19340' in (c.status or (0, ''))[1], 'naming the DataManager that is offline')
    c.move_to(0.0)
    check(wait_until(lambda: c.shows(0.0, 'Org/A/KeyData/a', payload('Org/A', 0.0))),
          'times already seen are served from the cache')
    cur, names, held = c.list_states()
    check(cur == 'Copy' and 'SA' in names and 'SB' in names, 'states are listed from the cache (%s)' % names)
    check(c.save_state('Other', '{}') is False, 'state edits are refused while the root is down')

    # The leaf restarts with no upstream reachable: it serves what it has.
    c.close()
    stop('leaf')
    stop('mid')
    start('leaf', 'mid')
    c = Client(PORTS['leaf'])
    c.set_items(['Org/A/*'])
    check(wait_until(lambda: c.status is not None and c.status[0] == 2), 'a leaf started offline says so')
    check(wait_until(lambda: c.state == 'Copy' and c.batch_time is not None and
                     c.data.get('Org/A/KeyData/a', b'').startswith(b'Org/A@')),
          'and serves its cache (t=%s)' % c.batch_time)

    start('root')
    start('mid', 'root')
    check(wait_until(lambda: c.status == (0, ''), 15), 'the chain is online again once the root is back')

    # A loop: the root linking to the leaf, which is below it.
    stop('root')
    start('root', 'leaf')
    check(wait_until(lambda: 'loop' in log_of('root'), 10), 'a link that would make a loop is refused')

    c.close()
finally:
    for p in procs.values():
        if p.poll() is None:
            p.terminate()
            p.wait(5)
    if failures:
        for n in PORTS:
            print('---- %s log' % n)
            print(log_of(n)[-3000:])
    for d in STORES.values():
        shutil.rmtree(d, ignore_errors=True)
        try:
            os.remove(d + '.log')
        except OSError:
            pass

print('%d failure(s)' % len(failures))
sys.exit(1 if failures else 0)
