"""End-to-end test: items removed upstream leave a cache (SPEC.md 5.8, 15.3).
Plain Python.

    python3 tests/test_cache_removals.py [path/to/dm]

Starts a root DataManager and a leaf that caches it, writes untimed items to the
root with DMLink's DMSource (as Static DMLink Senders do), and checks that what
the root removes disappears from the leaf's client and from the leaf's store:

  A. a state that has a time (a timed item exists), the leaf connected
  B. a state with untimed items only (no time), the leaf connected
  C. a project emptied completely ("start over"), the leaf connected
  D. an item removed while the leaf is down; the leaf restarts with the root up
  E. a project emptied while the leaf is down; the leaf restarts with the root up
  F. the root's store wiped (projects and states deleted, its .dm-id kept) while
     the leaf is down: the leaf drops those projects and states when it
     reconnects (15.2b), but keeps data it didn't get from this root
  G. a state with a time emptied while the leaf is down; when the leaf comes
     back, its client asks for items only after the link is up (as PVAR does)
  H. the same, with the root restarted too, so the state has no time and the
     root's batch has none (timed copies in the cache must still go)
  I. an item the root lists but can't read: the cache reports it dropped, and
     the root doesn't resend at once in a loop
"""
import importlib.util
import os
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
PORTS = {'root': 19350, 'leaf': 19351}
STORES = {n: tempfile.mkdtemp(prefix='cacherm_%s_' % n) for n in PORTS}
failures = []

spec = importlib.util.spec_from_file_location('DMLink', os.path.join(ROOT, 'paraview', 'DMLink.py'))
dmlink = importlib.util.module_from_spec(spec)
spec.loader.exec_module(dmlink)

MAGIC = 0x52474D44
HELLO = 1
BATCH_BEGIN, MANIFEST, ITEM, BATCH_END, BATCH_ACK, SET_ITEMS = 20, 21, 22, 23, 24, 25
TIME_STATE, STATE, UPSTREAM_STATUS = 40, 46, 50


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
        return self.b[self.o - 16:self.o]


class Client:
    """A client that acknowledges every batch and keeps the last manifest."""

    def __init__(self, port, state=''):
        self.sock = socket.create_connection(('127.0.0.1', port), timeout=10)
        self.lock = threading.Lock()
        self.held = {}
        self.batches = 0
        self.status = None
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
        manifest = {}
        try:
            while True:
                _, t, _, n = struct.unpack('<IHHQ', self._recv(16))
                r = Rd(self._recv(n))
                if t == UPSTREAM_STATUS:
                    self.status = r.u8()
                elif t == BATCH_BEGIN:
                    bid, _ = r.u64(), r.f64()
                    manifest = {}
                elif t == MANIFEST:
                    for _ in range(r.u32()):
                        a = r.str()
                        manifest[a] = r.hash()
                elif t == BATCH_END:
                    with self.lock:
                        self.held = dict(manifest)
                        self.batches += 1
                    self._send(BATCH_ACK, struct.pack('<QI', bid, 0))
        except (EOFError, OSError):
            pass

    def set_items(self, items):
        self._send(SET_ITEMS, struct.pack('<I', len(items)) + b''.join(s(i) for i in items))

    def has(self, addr):
        with self.lock:
            return addr in self.held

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


def leaf_files(project, key):
    """Files the leaf's store still has for a key (timed or untimed)."""
    d = os.path.join(STORES['leaf'], *project.split('/'), *key.split('/')[:-1])
    base = key.split('/')[-1]
    if not os.path.isdir(d):
        return []
    out = []
    for f in os.listdir(d):
        if not (f.startswith(base + '-') or f.startswith(base + '.u.')):
            continue   # <Name>.json is the key's header, not data
        if f.endswith('.tstep'):     # an absent marker isn't data
            try:
                import json
                if json.load(open(os.path.join(d, f))).get('dm_absent'):
                    continue
            except Exception:
                pass
        out.append(f)
    return sorted(out)


def leaf_shows(project, key):
    """Whether the leaf, serving from its own store, would show the key: a
    fresh client of the leaf, asked for the project, holds it."""
    c = Client(PORTS['leaf'], state=STATE_OF[project])
    c.set_items([project + '/*'])
    wait_until(lambda: c.batches > 0, 5)
    time.sleep(0.3)
    held = c.has(project + '/' + key)
    c.close()
    return held


STATE_OF = {}


def source(project, state):
    STATE_OF[project] = state
    return dmlink.DMSource('127.0.0.1', PORTS['root'], project, peer_name='test', state=state)


try:
    start('root')
    start('leaf', 'root')

    # ---- A: a state with a time, untimed items, leaf connected
    pa = 'Org/A'
    src = source(pa, 'SA')
    src.begin(0.0)
    src.item('Bounds/domain', {}, struct.pack('<6f', 0, 1, 0, 1, 0, 1))   # timed, as DMLink sends it
    src.end()
    src.put('KeyData/keep', {'n': 1}, b'keep'.ljust(32, b'.'))
    src.put('KeyData/gone', {'n': 1}, b'gone'.ljust(32, b'.'))
    ca = Client(PORTS['leaf'], state='SA')
    ca.set_items([pa + '/*'])
    check(wait_until(lambda: ca.has(pa + '/KeyData/gone') and ca.has(pa + '/KeyData/keep')),
          'A: untimed items reach a client of the cache')
    src.remove_untimed('KeyData/gone')
    check(wait_until(lambda: not ca.has(pa + '/KeyData/gone')),
          'A: an untimed item removed upstream leaves the cache\'s client')
    check(ca.has(pa + '/KeyData/keep'), 'A: the other item stays')
    check(wait_until(lambda: not leaf_files(pa, 'KeyData/gone')),
          'A: and leaves the cache\'s store (%s)' % leaf_files(pa, 'KeyData/gone'))

    # ---- B: untimed items only, so the state has no time
    pb = 'Org/B'
    srcb = source(pb, 'SB')
    srcb.put('KeyData/keep', {'n': 1}, b'keepB'.ljust(32, b'.'))
    srcb.put('KeyData/gone', {'n': 1}, b'goneB'.ljust(32, b'.'))
    cb = Client(PORTS['leaf'], state='SB')
    cb.set_items([pb + '/*'])
    check(wait_until(lambda: cb.has(pb + '/KeyData/gone') and cb.has(pb + '/KeyData/keep')),
          'B: untimed items of a state with no time reach a client of the cache')
    srcb.remove_untimed('KeyData/gone')
    check(wait_until(lambda: not cb.has(pb + '/KeyData/gone')),
          'B: an untimed item removed upstream leaves the cache\'s client')
    check(cb.has(pb + '/KeyData/keep'), 'B: the other item stays')
    check(wait_until(lambda: not leaf_files(pb, 'KeyData/gone')),
          'B: and leaves the cache\'s store (%s)' % leaf_files(pb, 'KeyData/gone'))

    # ---- C: the project emptied completely, as "start over" does
    srcb.remove_untimed('KeyData/keep')
    check(wait_until(lambda: not cb.has(pb + '/KeyData/keep')),
          'C: a project emptied upstream is empty for the cache\'s client (holds %s)' % sorted(cb.held))
    check(wait_until(lambda: not leaf_files(pb, 'KeyData/keep')),
          'C: and in the cache\'s store (%s)' % leaf_files(pb, 'KeyData/keep'))
    cb.close()
    # Project A too, with its client still connected (a headset during "start over"):
    # its timed bounds are dropped by rewriting them untimed, then removed, as
    # pvl_clear_project does.
    src.put('Bounds/domain', {}, struct.pack('<6f', 0, 0, 0, 0, 0, 0))
    src.remove_untimed('Bounds/domain')
    src.remove_untimed('KeyData/keep')
    check(wait_until(lambda: not ca.held, 10),
          'C: emptying a project that had a timed item empties it for a connected client of the cache (holds %s)'
          % sorted(ca.held))
    check(wait_until(lambda: not leaf_files(pa, 'KeyData/keep') and not leaf_files(pa, 'Bounds/domain')),
          'C: and in the cache\'s store (%s, %s)' % (leaf_files(pa, 'KeyData/keep'), leaf_files(pa, 'Bounds/domain')))
    ca.close()

    # ---- D: removed while the leaf is down
    pd = 'Org/D'
    srcd = source(pd, 'SD')
    srcd.put('KeyData/keep', {'n': 1}, b'keepD'.ljust(32, b'.'))
    srcd.put('KeyData/gone', {'n': 1}, b'goneD'.ljust(32, b'.'))
    check(wait_until(lambda: leaf_shows(pd, 'KeyData/gone')), 'D: the cache has the item')
    stop('leaf')
    srcd.remove_untimed('KeyData/gone')
    start('leaf', 'root')
    cd = Client(PORTS['leaf'], state='SD')
    cd.set_items([pd + '/*'])
    check(wait_until(lambda: cd.status == 0, 10), 'D: the restarted cache is online')
    check(wait_until(lambda: cd.has(pd + '/KeyData/keep')), 'D: it shows the remaining item')
    check(wait_until(lambda: not cd.has(pd + '/KeyData/gone')),
          'D: an item removed while the cache was down is gone after it reconnects')
    cd.close()

    # ---- E: a project emptied while the leaf is down (start over with the headset off)
    pe = 'Org/E'
    srce = source(pe, 'SE')
    srce.put('KeyData/one', {'n': 1}, b'oneE'.ljust(32, b'.'))
    srce.put('KeyData/two', {'n': 1}, b'twoE'.ljust(32, b'.'))
    check(wait_until(lambda: leaf_shows(pe, 'KeyData/one')), 'E: the cache has the items')
    stop('leaf')
    srce.remove_untimed('KeyData/one')
    srce.remove_untimed('KeyData/two')
    start('leaf', 'root')
    ce = Client(PORTS['leaf'], state='SE')
    ce.set_items([pe + '/*'])
    check(wait_until(lambda: ce.status == 0, 10), 'E: the restarted cache is online')
    check(wait_until(lambda: ce.batches > 0 and not ce.held, 10),
          'E: a project emptied while the cache was down is empty after it reconnects (holds %s)' % sorted(ce.held))
    check(wait_until(lambda: not leaf_files(pe, 'KeyData/one') and not leaf_files(pe, 'KeyData/two')),
          'E: and in the cache\'s store (%s)' % (leaf_files(pe, 'KeyData/one') + leaf_files(pe, 'KeyData/two')))
    ce.close()

    # ---- F: the root's store wiped while the leaf is down
    pf = 'Org/F'
    srcf = source(pf, 'SF')
    srcf.put('KeyData/one', {'n': 1}, b'oneF'.ljust(32, b'.'))
    check(wait_until(lambda: leaf_shows(pf, 'KeyData/one')), 'F: the cache has the item')
    for x in (src, srcb, srcd, srce, srcf):
        x.close()
    stop('leaf')
    leaf = STORES['leaf']
    import json
    sources = json.load(open(os.path.join(leaf, '.dm-cache.json')))
    check(pf in sources.get('projects', {}) and 'SF' in sources.get('states', {}),
          'F: the cache recorded where the project and state came from (%s)' % sources)
    # Data the cache didn't get from this root: another project and state.
    shutil.copytree(os.path.join(leaf, 'Org', 'F'), os.path.join(leaf, 'Other', 'X'))
    shutil.copy(os.path.join(leaf, '.states', 'SF.json'), os.path.join(leaf, '.states', 'SX.json'))
    stop('root')
    shutil.rmtree(os.path.join(STORES['root'], 'Org'))
    shutil.rmtree(os.path.join(STORES['root'], '.states'), ignore_errors=True)
    start('root')
    start('leaf', 'root')
    cf = Client(PORTS['leaf'])
    check(wait_until(lambda: cf.status == 0, 10), 'F: the restarted cache is online')
    gone = lambda: not os.path.exists(os.path.join(leaf, 'Org'))
    check(wait_until(gone, 10), 'F: the projects the root no longer has leave the cache (%s)'
          % (os.listdir(os.path.join(leaf, 'Org')) if not gone() else ''))
    states_left = lambda: sorted(f for f in os.listdir(os.path.join(leaf, '.states')) if f.endswith('.json'))
    check(wait_until(lambda: states_left() == ['SX.json'], 10),
          'F: so do its states, and only those (%s)' % states_left())
    check(os.path.isdir(os.path.join(leaf, 'Other', 'X')), 'F: a project from elsewhere stays')
    cf.close()

    # ---- G: a state with a time emptied while the leaf is down; the client asks late
    pg = 'Org/G'
    srcg = source(pg, 'SG')
    srcg.begin(0.0)
    srcg.item('Bounds/domain', {}, struct.pack('<6f', 0, 1, 0, 1, 0, 1))
    srcg.end()
    srcg.put('KeyData/one', {'n': 1}, b'oneG'.ljust(32, b'.'))
    srcg.put('KeyData/two', {'n': 1}, b'twoG'.ljust(32, b'.'))
    check(wait_until(lambda: leaf_shows(pg, 'KeyData/one')), 'G: the cache has the items')
    stop('leaf')
    for k in ('Bounds/domain', 'KeyData/one', 'KeyData/two'):   # as pvl_clear_project does
        srcg.put(k, {}, struct.pack('<6f', 0, 0, 0, 0, 0, 0) if k.startswith('Bounds/') else b'')
        srcg.remove_untimed(k)
    start('leaf', 'root')
    cg = Client(PORTS['leaf'], state='SG')
    time.sleep(1.0)   # the link is up and has had its first batch before the client asks
    cg.set_items([pg + '/*'])
    check(wait_until(lambda: cg.status == 0, 10), 'G: the restarted cache is online')
    check(wait_until(lambda: cg.batches > 0 and not cg.held, 10),
          'G: the emptied project is empty for a client that asks late (holds %s)' % sorted(cg.held))
    check(wait_until(lambda: not leaf_files(pg, 'KeyData/one') and not leaf_files(pg, 'KeyData/two')),
          'G: and in the cache\'s store (%s)' % (leaf_files(pg, 'KeyData/one') + leaf_files(pg, 'KeyData/two')))
    cg.close()
    srcg.close()

    # ---- H: as G, but the root restarts too, so its batch has no time
    ph = 'Org/H'
    srch = source(ph, 'SH')
    srch.begin(0.0)
    srch.item('Bounds/domain', {}, struct.pack('<6f', 0, 1, 0, 1, 0, 1))
    srch.end()
    srch.put('KeyData/one', {'n': 1}, b'oneH'.ljust(32, b'.'))
    check(wait_until(lambda: leaf_shows(ph, 'KeyData/one')), 'H: the cache has the items')
    stop('leaf')
    for k in ('Bounds/domain', 'KeyData/one'):
        srch.put(k, {}, struct.pack('<6f', 0, 0, 0, 0, 0, 0) if k.startswith('Bounds/') else b'')
        srch.remove_untimed(k)
    srch.close()
    stop('root')
    start('root')
    start('leaf', 'root')
    ch = Client(PORTS['leaf'], state='SH')
    time.sleep(1.0)
    ch.set_items([ph + '/*'])
    check(wait_until(lambda: ch.status == 0, 10), 'H: the restarted cache is online')
    check(wait_until(lambda: ch.batches > 0 and not ch.held, 10),
          'H: a project emptied before the root restarted is empty for the cache\'s client (holds %s)' % sorted(ch.held))
    check(wait_until(lambda: not leaf_files(ph, 'KeyData/one') and not leaf_files(ph, 'Bounds/domain')),
          'H: and in the cache\'s store (%s)' % (leaf_files(ph, 'KeyData/one') + leaf_files(ph, 'Bounds/domain')))
    ch.close()

    # ---- I: an item the root lists but can't read (its file gone) is reported
    # dropped by the cache; the root must not resend at once, in a loop
    pi = 'Org/I'
    srci = source(pi, 'SI')
    srci.put('KeyData/keep', {'n': 1}, b'keepI'.ljust(32, b'.'))
    srci.put('KeyData/broken', {'n': 1}, b'brokenI'.ljust(32, b'.'))
    kd = os.path.join(STORES['root'], *pi.split('/'), 'KeyData')
    for f in os.listdir(kd):
        if f.startswith('broken.u.'):
            os.remove(os.path.join(kd, f))
    before = log_of('root').count('dropped')
    ci = Client(PORTS['leaf'], state='SI')
    ci.set_items([pi + '/*'])
    check(wait_until(lambda: leaf_shows(pi, 'KeyData/keep')), 'I: the readable item reaches the cache')
    check('cannot read ' + pi + '/KeyData/broken' in log_of('root'), 'I: the root can\'t read the broken item')
    time.sleep(2.0)
    drops = log_of('root').count('dropped') - before
    check(drops <= 2, 'I: the root doesn\'t resend it in a loop (%d drops in ~2 s)' % drops)
    ci.close()
    srci.close()
finally:
    for p in procs.values():
        if p.poll() is None:
            p.terminate()
            p.wait(5)
    if failures:
        for n in PORTS:
            print('---- %s log' % n)
            print(log_of(n)[-2500:])
    for d in STORES.values():
        shutil.rmtree(d, ignore_errors=True)
        try:
            os.remove(d + '.log')
        except OSError:
            pass

print('%d failure(s)' % len(failures))
sys.exit(1 if failures else 0)
