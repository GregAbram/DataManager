"""End-to-end test of the ParaView plugin (paraview/DMLink.py).

    pvpython --force-offscreen-rendering tests/test_dmlink.py [path/to/dm]

Starts its own DataManager on a temporary store and port, drives ParaView
pipelines through the plugin, and checks what the store recorded. Exits
non-zero on failure.
"""
import glob
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time

import numpy as np
from paraview.simple import *  # noqa: F401,F403

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
DM = sys.argv[1] if len(sys.argv) > 1 else os.path.join(ROOT, 'build', 'dm')
PORT = 19310
STORE = tempfile.mkdtemp(prefix='dmlink_test_')
failures = []


def check(cond, msg):
    print(('ok   ' if cond else 'FAIL ') + msg, flush=True)
    if not cond:
        failures.append(msg)


def start_dm():
    p = subprocess.Popen([DM, '--store', STORE, '--port', str(PORT), '--no-discovery'],
                         stderr=subprocess.DEVNULL)
    time.sleep(0.7)
    return p


def read_item(project, name, t):
    """(meta, points, cells, scalars{}, vectors{}) of KeyData/<name> at time t
    (None: the untimed item), or 'absent'."""
    from DMLink import DMSource  # noqa: F401  (plugin module is importable after LoadPlugin)
    if t is None:
        base = os.path.join(STORE, project, 'KeyData', name + '.u')
        meta = json.load(open(base + '.json'))
    else:
        base = os.path.join(STORE, project, 'KeyData', '%s-%s' % (name, ('%g' % t)))
        meta = json.load(open(base + '.tstep'))
    if meta.get('dm_absent'):
        return 'absent'
    raw = np.fromfile(base + '.bin', dtype='<f4')
    n, nci = meta['num_points'], meta['num_cell_indices']
    off = 0
    pts = raw[:3 * n].reshape(-1, 3); off = 3 * n
    cells = np.frombuffer(raw[off:off + nci].tobytes(), dtype='<i4'); off += nci
    scalars, vectors = {}, {}
    for s in meta['scalarArrayNames']:
        scalars[s] = raw[off:off + n]; off += n
    for v in meta['vectorArrayNames']:
        vectors[v] = raw[off:off + 3 * n].reshape(-1, 3); off += 3 * n
    assert off == raw.size, 'size mismatch for %s' % base
    return meta, pts, cells, scalars, vectors


def cells_ok(meta, cells):
    i = count = 0
    while i < len(cells):
        k = cells[i]
        ids = cells[i + 1:i + 1 + k]
        if k <= 0 or (ids < 0).any() or (ids >= meta['num_points']).any():
            return False
        i += k + 1
        count += 1
    return count == meta['num_cells']


def read_state(name):
    path = os.path.join(STORE, '.states', name + '.json')
    return json.load(open(path)) if os.path.exists(path) else None


def untimed_writes(project, key):
    log = os.path.join(STORE, project, '.dm', 'timeline.log')
    return [j for j in (json.loads(l) for l in open(log)) if j.get('untimed') and j['key'] == key]


def times(project):
    out = subprocess.run([DM, 'ls', '--store', STORE, project], capture_output=True, text=True).stdout
    return out


LoadPlugin(os.path.join(ROOT, 'paraview', 'DMLink.py'), ns=globals())
view = GetActiveViewOrCreate('RenderView')
scene = GetAnimationScene()
scene.StartTime, scene.EndTime = 0, 1
dm = start_dm()
try:
    # ---- 1. topologies, animation, visibility, colormap, empty output, deletion
    wav = Wavelet()
    dom = DMLinkDomain(Input=wav); dom.TCPPort = PORT
    s_unnamed = DMLinkSender(Input=dom); s_unnamed.ItemName = 'unnamed'
    UpdatePipeline(proxy=s_unnamed)
    Render(); time.sleep(0.5)
    check(not os.path.exists(STORE) or not os.listdir(STORE),
          'nothing stored without an institution and a project')
    Delete(s_unnamed)
    dom.Institution = 'T'; dom.Project = 'main'
    con = Contour(Input=dom); con.ContourBy = ['POINTS', 'RTData']; con.Isosurfaces = [150]
    con.ComputeScalars = 1
    s_con = DMLinkSender(Input=con)
    slc = Contour(Input=Slice(Input=dom)); slc.ContourBy = ['POINTS', 'RTData']; slc.Isosurfaces = [150]
    s_lin = DMLinkSender(Input=slc); s_lin.ItemName = 'isolines'
    mp = MaskPoints(Input=dom); mp.OnRatio = 50; mp.GenerateVertices = 1
    s_pts = DMLinkSender(Input=mp)
    for snd in (s_con, s_lin, s_pts):
        snd.Time = 'Timed'   # this script changes properties itself: Auto can't tell
    ColorBy(Show(s_con, view), ('POINTS', 'RTData'))
    Show(s_lin, view); Show(s_pts, view)
    for i in range(5):
        con.Isosurfaces = [100 + 30 * i]
        scene.AnimationTime = i / 4.0
        Render(view)
    Hide(s_pts, view); Render(view)
    GetColorTransferFunction('RTData').ApplyPreset('Cool to Warm', True); Render(view)
    con.Isosurfaces = [1000]; Render(view)
    Delete(s_lin); del s_lin; Render(view)

    m, pts, cells, sc, vec = read_item('T/main', 'Contour1', 0)
    check(m['meshTopology'] == 0 and cells_ok(m, cells), 'contour stored as valid triangles')
    check('Normals' in vec and abs(np.linalg.norm(vec['Normals'], axis=1).mean() - 1) < 1e-3,
          'contour has unit normals')
    check(m.get('colorBy', {}).get('array') == 'RTData' and 'RTData' in sc, 'contour colored by RTData')
    check(abs(pts[:, 2].min() + 10) < 1e-4 and abs(pts[:, 2].max() - 10) < 1e-4,
          'coordinates are ParaView\'s (no z flip): z in [-10, 10]')
    tl = times('T/main')
    check('5 timestep(s)' in tl, 'five timesteps recorded')
    check(read_item('T/main', 'Contour1', 1) == 'absent', 'empty contour recorded as absent')
    m, _, cells, _, _ = read_item('T/main', 'isolines', 0)
    check(m['meshTopology'] == 4 and cells_ok(m, cells), 'slice contour stored as line strips')
    check(read_item('T/main', 'isolines', 1) == 'absent', 'deleted sender removed')
    m, _, cells, _, _ = read_item('T/main', 'MaskPoints1', 0)
    check(m['meshTopology'] == 5 and m['num_cells'] == 0 and cells.size == 0,
          'masked points stored as points, with no cells')
    vis = glob.glob(os.path.join(STORE, 'T/main/Visibility/MaskPoints1-1.bin'))
    check(vis and open(vis[0], 'rb').read() == b'\x00', 'hiding recorded as Visibility 0')
    check(not glob.glob(os.path.join(STORE, 'T/main/Colormap/RTData-*.bin'))
          and os.path.exists(os.path.join(STORE, 'T/main/Colormap/RTData.u.bin')),
          'colormap stored untimed (a color map applies at every time)')
    check(len(untimed_writes('T/main', 'Colormap/RTData')) == 2, 'colormap change recorded')

    # States (SPEC.md 14.3): DMLink made Institution-Project, current as the first.
    st = read_state('T-main')
    check(st == {'data': ['T/main/*']}, 'state T-main made with the project as its data: %s' % st)
    check(open(os.path.join(STORE, '.states', 'current')).read().strip() == 'T-main',
          'the first state made is current')
    dom.State = 'Demo'; Render(view)
    time.sleep(0.5)
    check(read_state('Demo') == {'data': ['T/main/*']}, 'State field: project added to state Demo')
    check(open(os.path.join(STORE, '.states', 'current')).read().strip() == 'T-main',
          'a later state does not become current')

    # ---- 2. array selection, cell data, multiblock
    dom2 = dom   # one project per session
    calc = Calculator(Input=dom2); calc.ResultArrayName = 'Twice'; calc.Function = 'RTData*2'
    c2 = Contour(Input=calc); c2.ContourBy = ['POINTS', 'RTData']; c2.Isosurfaces = [150]
    c2.ComputeScalars = 1
    s1 = DMLinkSender(Input=c2); s1.ItemName = 'selected'
    s1.UpdatePipeline()
    s1.UpdatePropertyInformation()   # the GUI does this after Apply
    s1.Arrays = ['Twice', 'Normals']
    s2 = DMLinkSender(Input=ExtractSurface(Input=PointDatatoCellData(Input=dom2)))
    s2.ItemName = 'celldata'
    s3 = DMLinkSender(Input=GroupDatasets(Input=[c2, Sphere()])); s3.ItemName = 'multiblock'
    for s in (s1, s2, s3):
        Show(s, view)
    Render(view)
    # Nothing here changes with time: Auto sends these untimed.
    m, _, _, sc, vec = read_item('T/main', 'selected', None)
    check(list(sc) == ['Twice'] and 'Normals' in vec, 'array selection honoured')
    m, _, _, sc, vec = read_item('T/main', 'celldata', None)
    check('RTData' in sc and 'Normals' in vec, 'cell data converted to point data, normals computed')
    m, _, _, _, vec = read_item('T/main', 'multiblock', None)
    check(m['num_points'] == 3084 and 'Normals' in vec, 'multiblock merged (all blocks)')

    # ---- 2b. Time: Auto, Static and Timed (SPEC.md 5.8)
    def files(name, kind='KeyData'):
        d = os.path.join(STORE, 'T/main', kind)
        return (sorted(os.path.basename(f) for f in glob.glob(os.path.join(d, name + '-*.tstep'))),
                os.path.exists(os.path.join(d, name + '.u.bin')))
    sph = Sphere()
    s5 = DMLinkSender(Input=sph); s5.ItemName = 'ball'
    Show(s5, view); Render(view)
    timed, untimed = files('ball')
    check(untimed and not timed, 'Auto: an input that does not change with time goes untimed')
    check(files('ball', 'Visibility') == ([], True), 'and so does its Visibility')
    n = len(untimed_writes('T/main', 'KeyData/ball'))
    scene.AnimationTime = 0.25; Render(view)
    scene.AnimationTime = 0.75; Render(view)
    check(len(untimed_writes('T/main', 'KeyData/ball')) == n, 'not sent again when only the time changes')
    sph.Radius = 0.7; Render(view)
    check(len(untimed_writes('T/main', 'KeyData/ball')) == n + 1, 'sent again when it changes')

    track = GetAnimationTrack('Radius', proxy=sph)
    k0, k1 = CompositeKeyFrame(), CompositeKeyFrame()
    k0.KeyTime, k0.KeyValues, k1.KeyTime, k1.KeyValues = 0, [0.3], 1, [0.9]
    track.KeyFrames = [k0, k1]
    scene.AnimationTime = 0.5; Render(view)
    timed, untimed = files('ball')
    check(timed == ['ball-0.5.tstep'] and not untimed,
          'Auto: animated in the Animation View, it goes timed and its untimed version is dropped')
    check(files('ball', 'Visibility')[0] == ['ball-0.5.tstep'], 'and its Visibility too')
    s5.Time = 'Static'; Render(view)
    timed, untimed = files('ball')
    check(untimed and not timed, 'Static overrides Auto, and drops its timeline')
    Delete(track); del track
    Delete(s5); del s5; Render(view)
    check(files('ball') == ([], False) and files('ball', 'Visibility') == ([], False),
          'deleting a static sender removes its item and Visibility')

    tsrc = TimeSource()   # reports timesteps, as a time-varying reader does
    s6 = DMLinkSender(Input=tsrc); s6.ItemName = 'stepped'
    Show(s6, view); scene.AnimationTime = 0.5; Render(view)
    timed, untimed = files('stepped')
    check(timed and not untimed, 'Auto: an input with timesteps goes timed %s' % timed)
    Delete(s6); del s6; Render(view)

    # ---- 3. DataManager down: nothing lost, ParaView does not hang
    dm.terminate(); dm.wait()
    c3 = Contour(Input=dom); c3.ContourBy = ['POINTS', 'RTData']; c3.Isosurfaces = [150]
    scene.AnimationTime = 0   # before Show: Show executes the pipeline at the current time
    s4 = DMLinkSender(Input=c3); s4.ItemName = 'down'; s4.Time = 'Timed'; Show(s4, view)
    t0 = time.time(); Render(view); dt = time.time() - t0
    check(dt < 3, 'render with DataManager down returns quickly (%.2fs)' % dt)
    dm = start_dm()
    time.sleep(5.2)   # past the plugin's retry interval
    scene.AnimationTime = 0.5; c3.Isosurfaces = [200]; Render(view)
    stored = sorted(os.path.basename(f) for f in glob.glob(os.path.join(STORE, 'T/main/KeyData/down-*.tstep')))
    check(stored == ['down-0.5.tstep', 'down-0.tstep'],
          'batches queued while down are stored at their own times %s' % stored)

    # ---- 4. The view DMLink flushes on goes away (closed, Reset Session, state loaded)
    Delete(view); del view
    view = CreateView('RenderView'); SetActiveView(view)
    s7 = DMLinkSender(Input=Sphere()); s7.ItemName = 'newview'
    Show(s7, view); Render(view)
    check(os.path.exists(os.path.join(STORE, 'T/main/KeyData/newview.u.bin')),
          'still sends after its view is replaced')
finally:
    dm.terminate()
    shutil.rmtree(STORE, ignore_errors=True)

# A contour at the data's maximum is one point and no cells: nothing to draw, not a point cloud.
import importlib.util
spec = importlib.util.spec_from_file_location('dmlink_lib', os.path.join(ROOT, 'paraview', 'DMLink.py'))
lib = importlib.util.module_from_spec(spec)
spec.loader.exec_module(lib)
wav = Wavelet()
top = servermanager.Fetch(wav).GetPointData().GetArray('RTData').GetRange()[1]
stray = Contour(Input=wav); stray.ContourBy = ['POINTS', 'RTData']; stray.Isosurfaces = [top]
stray.UpdatePipeline()
out = servermanager.Fetch(stray)
check(out.GetNumberOfPoints() == 1 and lib.build_keydata(out) is None, 'point with no cells is not sent as points')

print('%d failure(s)' % len(failures))
sys.exit(1 if failures else 0)
