"""End-to-end test of abr_server's link to DataManager states
(abr_server/abr_server/dm_publisher.py, SPEC.md 14.3). Plain Python; no Django.

    python3 tests/test_abr_states.py [path/to/dm]

Starts its own DataManager on a temporary store and port, writes two projects
with DMLink's DMSource, and drives the link as abr_server does.
"""
import importlib
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import types

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
DM = sys.argv[1] if len(sys.argv) > 1 else os.path.join(ROOT, 'build', 'dm')
PORT = 19320
STORE = tempfile.mkdtemp(prefix='abr_states_store_')
VISASSETS = tempfile.mkdtemp(prefix='abr_states_va_')
failures = []

# The link's package, without abr_server/__init__.py (which needs Django).
pkg = types.ModuleType('abrlink')
pkg.__path__ = [os.path.join(ROOT, 'abr_server', 'abr_server')]
sys.modules['abrlink'] = pkg
link_mod = importlib.import_module('abrlink.dm_publisher')
dmlink = importlib.import_module('abrlink.DMLink')


def check(cond, msg):
    print(('ok   ' if cond else 'FAIL ') + msg, flush=True)
    if not cond:
        failures.append(msg)


def wait_until(pred, seconds=5):
    end = time.time() + seconds
    while time.time() < end:
        if pred():
            return True
        time.sleep(0.02)
    return False


def read_state(name):
    path = os.path.join(STORE, '.states', name + '.json')
    return json.load(open(path)) if os.path.exists(path) else None


def current():
    path = os.path.join(STORE, '.states', 'current')
    return open(path).read().strip() if os.path.exists(path) else ''


def write_project(project, times):
    src = dmlink.DMSource('127.0.0.1', PORT, project, peer_name='test', state=project.replace('/', '-'))
    for t in times:
        src.begin(t)
        src.item('KeyData/a', {'meshTopology': 5, 'num_points': 1, 'num_cells': 1, 'num_cell_indices': 2,
                               'scalarArrayNames': [], 'vectorArrayNames': []},
                 bytes(20))
        src.end()
    src.close()


UUID = '0a1b2c3d-0000-4000-8000-000000000001'


def abr_state(paths, uuid=None, tag=''):
    impressions = {}
    for i, p in enumerate(paths):
        inputs = {'Key Data': {'inputGenre': 'KeyData', 'inputValue': p}}
        if uuid:
            inputs['Colormap'] = {'inputGenre': 'VisAsset', 'inputValue': uuid}
        impressions['impression%d' % i] = {'inputValues': inputs}
    return {'version': '0.2.0', 'name': tag, 'impressions': impressions}


dm = subprocess.Popen([DM, '--store', STORE, '--port', str(PORT), '--no-discovery'],
                      stderr=subprocess.DEVNULL)
time.sleep(0.7)
link = None
try:
    write_project('T/p', [0, 10])
    write_project('U/q', [100, 110])
    check(current() == 'T-p', 'DMLink made T-p current')

    os.makedirs(os.path.join(VISASSETS, UUID))
    with open(os.path.join(VISASSETS, UUID, 'artifact.json'), 'w') as f:
        f.write('{"uuid": "%s"}' % UUID)

    seen = []
    link = link_mod.DMStateLink('127.0.0.1', PORT, VISASSETS, lambda name, abr: seen.append((name, abr)))
    link.start()
    check(link.wait_for_first_state(5), 'first state received')
    check(wait_until(lambda: seen == [('T-p', None)]), 'loads the current state, with no ABR part yet: %s' % seen)

    # Edits to a named state go live, keeping its data.
    edit = abr_state(['T/p/KeyData/a'], UUID, 'one')
    link.publish(edit)
    check(wait_until(lambda: (read_state('T-p') or {}).get('abr') == edit), 'an edit is saved to T-p')
    check(read_state('T-p')['data'] == ['T/p/*'], 'the state keeps its data')
    check(os.path.exists(os.path.join(STORE, '.visassets', 'VisAsset', UUID + '.u.bin')),
          'the VisAsset it uses is written for every state')
    time.sleep(0.3)
    check(len(seen) == 1, 'its own save is not loaded back')

    # Someone else saving the current state: loaded.
    other = dmlink.DMSource('127.0.0.1', PORT, '', peer_name='other', role=dmlink.ROLE_CONTROL)
    theirs = abr_state(['T/p/KeyData/a'], None, 'theirs')
    other.save_state('T-p', {'data': ['T/p/*'], 'abr': theirs})
    check(wait_until(lambda: len(seen) == 2 and seen[-1] == ('T-p', theirs)), 'another writer\'s save is loaded')

    # Save As: a copy, made current; data from the projects it uses; a warning
    # for time ranges that don't overlap.
    both = abr_state(['T/p/KeyData/a', 'U/q/KeyData/a'], None, 'both')
    link.data = []   # as for a state with no data list
    link.save_as('Copy', both)
    check(current() == 'Copy' and link.name == 'Copy', 'Save As makes the copy current')
    check(read_state('Copy') == {'data': ['T/p/*', 'U/q/*'], 'abr': both},
          'the copy has the data its ABR state uses: %s' % read_state('Copy'))
    check('do not overlap' in link.warning, 'warns that the time ranges do not overlap')
    time.sleep(0.3)
    check(len(seen) == 2, 'Save As is not loaded back')
    try:
        link.save_as('bad/name', both)
        check(False, 'invalid name refused')
    except ValueError:
        check(True, 'invalid name refused')

    # Listing, opening, deleting.
    cur, names = link.list()
    check(cur == 'Copy' and names == ['Copy', 'T-p', 'U-q'], 'list: %s %s' % (cur, names))
    link.open('T-p')
    check(wait_until(lambda: seen[-1] == ('T-p', theirs)), 'open loads the state')
    try:
        link.delete('T-p')
        check(False, 'the current state cannot be deleted')
    except dmlink.DMError:
        check(True, 'the current state cannot be deleted')
    link.delete('Copy')
    check(read_state('Copy') is None, 'delete removes a state')

    check(link.name == 'T-p', 'following T-p again')
    other.close()
finally:
    if link is not None:
        link.stop()
    dm.terminate()
    dm.wait()
    shutil.rmtree(STORE, ignore_errors=True)
    shutil.rmtree(VISASSETS, ignore_errors=True)

print('%d failure(s)' % len(failures))
sys.exit(1 if failures else 0)
