# Vendored from the DataManager repository (paraview/DMLink.py): the DataManager
# source protocol. Keep in step with that file; only its plain-Python part is
# used here (the ParaView filters are skipped when ParaView is not present).
"""
DMLink.py -- ParaView plugin that writes pipeline data into a DataManager
=========================================================================
Replaces PVLink.py and SendToABR.py (SPEC.md section 12). One file, three uses:

  * ParaView plugin: Tools -> Manage Plugins -> Load New... -> this file
    (tick Auto Load). Adds Filters -> DataManager -> "DMLink Domain" and
    "DMLink Sender". On a remote pvserver, load it on the server too.
  * Library (plain Python, no ParaView needed): DMSource, the source side of
    the DataManager protocol.
  * Command line: stream an existing ABR media project into a DataManager:
        python3 DMLink.py --institution GDA --project live --from-abr path/to/GDA/series

Pipeline use
------------
    Reader -> DMLink Domain -> ... -> Contour -> DMLink Sender
                                   -> Slice   -> DMLink Sender

DMLink Domain holds the DataManager address, the institution and the project
(both required), and sends the domain bounds. A ParaView session writes one project: with several
DMLink Domain filters, use the same address, institution and project in each. Its optional State
names the DataManager state that shows the project (SPEC.md 14.3); left empty, it is
Institution-Project. DMLink creates that state if needed and adds the project to its data, so
PVLink apps show it with no other step. Each DMLink Sender sends its input as one KeyData item
(SPEC.md 6.1-6.2): all point arrays by default ("Arrays" chooses), cell data
converted to point data, normals computed for surfaces, and the display's
color-by array and colormap. Everything that changed during one render is
sent as one batch when the render ends, keyed by the animation time.

Data is sent in ParaView's own coordinates; receivers convert (SPEC.md 4).

Set DMLINK_VERBOSE=1 for per-batch logging.
"""

import json
import os
import socket
import weakref
import struct
import sys
import time

DMLINK_VERSION = "2.0"
VERBOSE = os.environ.get('DMLINK_VERBOSE', '') not in ('', '0', 'false', 'False')


def _log(msg):
    if VERBOSE:
        print('DMLink: ' + msg, flush=True)


# =====================================================================
# Protocol (SPEC.md 5 and 14) -- standard library only
# =====================================================================

MAGIC = 0x52474D44
PROTOCOL_MAJOR, PROTOCOL_MINOR = 2, 0
HELLO, WELCOME, REJECT, ERROR, PING, PONG = 1, 2, 3, 4, 5, 6
SRC_BATCH_BEGIN, SRC_ITEM, SRC_REMOVE, SRC_BATCH_END, BATCH_STORED = 10, 11, 12, 13, 14
PUT, REMOVE_UNTIMED, PUT_STORED = 15, 16, 17
BATCH_BEGIN, MANIFEST, ITEM, BATCH_END, BATCH_ACK = 20, 21, 22, 23, 24
SET_ITEMS, GET_TIME_RANGE, TIME_RANGE = 25, 26, 27
MOVE_TO, LIST_PROJECTS, SWEEP, TIME_STATE, PROJECT_LIST = 32, 38, 39, 40, 41
SAVE_STATE, SET_CURRENT_STATE, LIST_STATES, STATE_LIST = 42, 43, 44, 45
STATE, DATA_NOTICE, SET_STATE, DELETE_STATE = 46, 47, 48, 49
ROLE_SOURCE, ROLE_CLIENT, ROLE_CONTROL = 1, 2, 3
DEFAULT_PORT = 9010


class DMError(Exception):
    pass


def _str(s):
    b = s.encode('utf-8')
    return struct.pack('<I', len(b)) + b


def project_name(institution, project):
    """The store's name for a project, 'Institution/Project'. Both parts are
    required, and each is one folder in the store."""
    # ParaView passes None for an empty field.
    parts = {'Institution': str(institution or '').strip(), 'Project': str(project or '').strip()}
    for label, part in parts.items():
        if not part:
            raise ValueError('%s is required' % label)
        if '/' in part or '\\' in part:
            raise ValueError('%s cannot contain a slash: %s' % (label, part))
    return '%s/%s' % (parts['Institution'], parts['Project'])


def default_state_name(project):
    """The state DMLink makes for a project when DMLink Domain names none:
    'Institution-Project' (state names have no slash)."""
    return project.replace('/', '-')


def check_state_name(name):
    """Raises ValueError unless `name` is a valid state name (SPEC.md 14.3)."""
    if (not name or len(name) > 128 or name[0] in '. ' or name[-1] in '. '
            or any(c in name for c in '/\\:*?"<>|') or any(ord(c) < 32 for c in name)):
        raise ValueError('invalid state name: %r' % name)
    return name


class DMSource:
    """A connection to a DataManager that writes a project.

        src = DMSource('127.0.0.1', 9010, 'Org/Project', peer_name='ParaView', state='Org-Project')
        src.begin(time)
        src.item('KeyData/contour', meta_dict, data_bytes)
        src.remove('KeyData/old')
        src.end()            # waits until the DataManager has stored the batch
        src.close()

    `state` names a DataManager state (SPEC.md 14.3) that the DataManager
    creates if needed, with this project added to its data.

    A control connection (role=ROLE_CONTROL, project '') follows a state
    instead ('' for the DataManager's current one) and can save states and
    write VisAssets, which belong to every state:

        ctl = DMSource(host, port, '', role=ROLE_CONTROL)
        ctl.put('VisAsset/' + uuid, {'uuid': uuid}, bundle_dir(path))
        ctl.save_state('Demo', {'data': ['Org/Project/*'], 'abr': abr_state})
    """

    def __init__(self, host, port, project, peer_name='DMLink', token='', timeout=10.0,
                 role=ROLE_SOURCE, state=''):
        self.sock = socket.create_connection((host, port), timeout=timeout)
        self.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self.sock.settimeout(None)
        self.seq = 0
        self.request_id = 0
        hello = (struct.pack('<HHBI', PROTOCOL_MAJOR, PROTOCOL_MINOR, role, 0) + _str(peer_name)
                 + _str(project) + _str(token) + _str(state))
        self._send(HELLO, hello)
        mtype, payload = self._recv()
        if mtype == REJECT:
            code = struct.unpack_from('<H', payload)[0]
            self.close()
            raise DMError('rejected (%d): %s' % (code, self._read_str(payload, 2)[0]))
        if mtype != WELCOME:
            self.close()
            raise DMError('unexpected reply type %d' % mtype)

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
                print('DMLink: DataManager error %d: %s' % (code, self._read_str(payload, 2)[0]),
                      file=sys.stderr, flush=True)

    def put(self, key, meta, data):
        """Writes the current version of an untimed item; waits until stored.
        From a control connection, only 'VisAsset/<uuid>'."""
        if isinstance(meta, dict):
            meta = json.dumps(meta, separators=(',', ':'))
        mb = meta.encode('utf-8')
        data = bytes(data)
        self.request_id += 1
        self._send(PUT, struct.pack('<Q', self.request_id) + _str(key) + struct.pack('<I', len(mb))
                   + mb + struct.pack('<Q', len(data)) + data)
        self._wait_put(self.request_id)

    def remove_untimed(self, key):
        self.request_id += 1
        self._send(REMOVE_UNTIMED, struct.pack('<Q', self.request_id) + _str(key))
        self._wait_put(self.request_id)

    def save_state(self, name, doc):
        """Saves a state (a dict or JSON text) under `name` and makes it the
        DataManager's current state; waits until stored."""
        text = doc if isinstance(doc, str) else json.dumps(doc, separators=(',', ':'))
        self.request_id += 1
        self._send(SAVE_STATE, struct.pack('<Q', self.request_id) + _str(name) + _str(text))
        self._wait_put(self.request_id)

    def _wait_put(self, rid):
        while True:
            mtype, payload = self._recv()   # other messages (e.g. state, time) are skipped
            if mtype == PUT_STORED:
                got, status = struct.unpack_from('<QH', payload)
                if got != rid:
                    continue
                if status != 0:
                    raise DMError('not stored: %s' % self._read_str(payload, 10)[0])
                return

    def close(self):
        try:
            self.sock.close()
        except OSError:
            pass


def bundle_dir(path):
    """A VisAsset directory as a file bundle (SPEC.md 6.4)."""
    files = []
    for dirpath, _, names in os.walk(path):
        for n in sorted(names):
            full = os.path.join(dirpath, n)
            rel = os.path.relpath(full, path).replace(os.sep, '/')
            with open(full, 'rb') as f:
                files.append((rel, f.read()))
    out = [struct.pack('<I', len(files))]
    for rel, data in files:
        out += [_str(rel), struct.pack('<Q', len(data)), data]
    return b''.join(out)


def unbundle(data):
    """{relative_path: bytes} from a file bundle."""
    n = struct.unpack_from('<I', data, 0)[0]
    off, out = 4, {}
    for _ in range(n):
        ln = struct.unpack_from('<I', data, off)[0]
        rel = data[off + 4:off + 4 + ln].decode('utf-8')
        off += 4 + ln
        size = struct.unpack_from('<Q', data, off)[0]
        off += 8
        out[rel] = data[off:off + size]
        off += size
    return out


# =====================================================================
# ParaView side
# =====================================================================

try:
    import numpy as np
    import vtk
    from vtkmodules.util.numpy_support import vtk_to_numpy
    from vtkmodules.util.vtkAlgorithm import VTKPythonAlgorithmBase
    from paraview.util.vtkAlgorithm import smdomain, smhint, smproperty, smproxy
    _HAVE_PARAVIEW = True
except ImportError:
    _HAVE_PARAVIEW = False


# ABR DataTopology (SPEC.md 6.1)
TOPO_TRIANGLES, TOPO_LINESTRIP, TOPO_POINTS = 0, 4, 5


def build_keydata(data, array_enabled=None, color_by='', compute_normals=True):
    """Converts a vtkDataObject into a KeyData item (SPEC.md 6.1-6.2).

    Returns (meta_dict, data_bytes), or None if there is nothing to send.
    array_enabled(name) -> bool chooses arrays (default: all).
    """
    from vtkmodules.vtkFiltersCore import (vtkCellDataToPointData, vtkPolyDataNormals,
                                           vtkTriangleFilter)
    from vtkmodules.vtkFiltersGeometry import vtkDataSetSurfaceFilter
    from vtkmodules.vtkCommonDataModel import vtkPolyData, vtkCompositeDataSet

    if data is None:
        return None
    if isinstance(data, vtkCompositeDataSet):
        try:
            from vtkmodules.vtkFiltersCore import vtkMergeBlocks
        except ImportError:
            from vtkmodules.vtkFiltersParallel import vtkMergeBlocks
        mb = vtkMergeBlocks()
        mb.SetInputData(data)
        mb.Update()
        data = mb.GetOutput()
    if data.GetNumberOfPoints() == 0:
        return None

    # Cell data -> point data (SPEC.md 13, decision 7).
    if data.GetCellData().GetNumberOfArrays() > 0:
        c2p = vtkCellDataToPointData()
        c2p.SetInputData(data)
        c2p.PassCellDataOff()
        c2p.Update()
        data = c2p.GetOutput()

    if isinstance(data, vtkPolyData):
        poly = data
    else:
        surf = vtkDataSetSurfaceFilter()
        surf.SetInputData(data)
        surf.Update()
        poly = surf.GetOutput()

    n_polys = poly.GetNumberOfPolys() + poly.GetNumberOfStrips()
    n_lines = poly.GetNumberOfLines()
    n_verts = poly.GetNumberOfVerts()

    if n_polys > 0:
        if n_lines or n_verts:
            _log('item has surfaces plus %d lines / %d vertices; sending surfaces only'
                 % (n_lines, n_verts))
        tri = vtkTriangleFilter()
        tri.SetInputData(poly)
        tri.PassLinesOff()
        tri.PassVertsOff()
        tri.Update()
        poly = tri.GetOutput()
        has_normals = poly.GetPointData().GetNormals() is not None or (
            poly.GetPointData().GetArray('Normals') is not None)
        if compute_normals and not has_normals:
            pn = vtkPolyDataNormals()
            pn.SetInputData(poly)
            pn.ComputePointNormalsOn()
            pn.ComputeCellNormalsOff()
            pn.SplittingOff()
            pn.Update()
            poly = pn.GetOutput()
        topology = TOPO_TRIANGLES
        cells = _legacy_cells(poly.GetPolys())
        n_cells = poly.GetNumberOfPolys()
    elif n_lines > 0:
        # Join segments into polylines (contours of slices arrive as two-point
        # segments): fewer cells, and receivers can draw continuous tubes.
        from vtkmodules.vtkFiltersCore import vtkStripper
        st = vtkStripper()
        st.SetInputData(poly)
        st.JoinContiguousSegmentsOn()
        st.Update()
        poly = st.GetOutput()
        n_lines = poly.GetNumberOfLines()
        topology = TOPO_LINESTRIP
        cells = _legacy_cells(poly.GetLines())
        n_cells = n_lines
    elif n_verts == 0:
        return None   # points with no cells draw nothing, e.g. a contour at the data's maximum
    else:
        # Every point is drawn once, so no cells are sent (SPEC.md 6.2).
        topology = TOPO_POINTS
        cells = np.zeros(0, np.int32)
        n_cells = 0

    n_points = poly.GetNumberOfPoints()
    if n_points == 0 or (n_cells == 0 and topology != TOPO_POINTS):
        return None

    points = np.nan_to_num(vtk_to_numpy(poly.GetPoints().GetData())).astype('<f4')

    pd = poly.GetPointData()
    if pd.GetNormals() is None:
        named = pd.GetArray('Normals')   # e.g. lost the attribute when blocks were merged
        if named is not None and named.GetNumberOfComponents() == 3:
            pd.SetNormals(named)
    normals = pd.GetNormals()
    normals_name = normals.GetName() if normals is not None else None
    scalars, vectors = [], []
    for i in range(pd.GetNumberOfArrays()):
        arr = pd.GetArray(i)
        if arr is None:
            continue
        name = arr.GetName() or ''
        if not name or name.startswith('vtk') or name == normals_name:
            continue   # unnamed, VTK-internal (vtkGhostType, vtkValidPointMask, ...), or normals
        if array_enabled is not None and not array_enabled(name):
            continue
        a = np.nan_to_num(vtk_to_numpy(arr)).astype('<f4')
        comps = arr.GetNumberOfComponents()
        if comps == 1:
            scalars.append((name, a.reshape(-1)))
        elif comps == 3:
            vectors.append((name, a.reshape(-1, 3)))
    if normals is not None and (array_enabled is None or not normals_name
                                or array_enabled(normals_name)):
        vectors.append(('Normals', np.nan_to_num(vtk_to_numpy(normals)).astype('<f4').reshape(-1, 3)))

    b = poly.GetBounds()
    meta = {
        'meshTopology': topology,
        'num_points': int(n_points),
        'num_cells': int(n_cells),
        'num_cell_indices': int(cells.size),
        'dimensions': [0, 0, 0],
        'bounds': {
            'm_Center': {'x': (b[0] + b[1]) / 2, 'y': (b[2] + b[3]) / 2, 'z': (b[4] + b[5]) / 2},
            'm_Extent': {'x': (b[1] - b[0]) / 2, 'y': (b[3] - b[2]) / 2, 'z': (b[5] - b[4]) / 2},
        },
        'scalarArrayNames': [n for n, _ in scalars],
        'scalarMins': [float(a.min()) if a.size else 0.0 for _, a in scalars],
        'scalarMaxes': [float(a.max()) if a.size else 0.0 for _, a in scalars],
        'vectorArrayNames': [n for n, _ in vectors],
    }
    if color_by and (color_by in meta['scalarArrayNames'] or color_by in meta['vectorArrayNames']):
        meta['colorBy'] = {'array': color_by, 'colormap': 'Colormap/' + color_by}

    parts = [points.tobytes(), cells.astype('<i4').tobytes()]
    parts += [a.tobytes() for _, a in scalars]
    parts += [a.tobytes() for _, a in vectors]
    return meta, b''.join(parts)


def _legacy_cells(cell_array):
    """VTK legacy cell list: for each cell, its point count then its point ids."""
    ids = vtk.vtkIdTypeArray()
    cell_array.ExportLegacyFormat(ids)
    return vtk_to_numpy(ids).astype(np.int32)


def build_colormap(var_name, lut):
    """Colormap item data (SPEC.md 6.3): name, LUT range, 256 RGB samples."""
    pts = np.array(lut.RGBPoints, dtype=np.float64).reshape(-1, 4)
    lo, hi = float(pts[0, 0]), float(pts[-1, 0])
    if hi <= lo:
        hi = lo + 1.0
    x = (pts[:, 0] - lo) / (hi - lo)
    t = np.linspace(0.0, 1.0, 256)
    rgb = np.column_stack([np.interp(t, x, pts[:, c]) for c in (1, 2, 3)]).astype('<f4')
    nb = var_name.encode('utf-8')
    return struct.pack('<I', len(nb)) + nb + struct.pack('<ffi', lo, hi, 256) + rgb.tobytes()


class DMLinkManager:
    """Session-global: the DataManager connection, staged items, and the
    render observer that sends one batch per render."""

    RETRY_SECONDS = 5.0

    def __init__(self):
        self.host, self.port, self.project, self.state = '127.0.0.1', DEFAULT_PORT, '', ''
        self._src = None
        self._staged = {}          # key -> (meta, data); None means REMOVE
        self._backlog = []         # [(time, batch)] not yet stored by the DataManager
        self._last = {}            # key -> (meta, data) last staged, for resend after reconnect
        self._sent = set()         # keys the DataManager currently holds from us
        self._untimed = {}         # key -> (meta, data) to PUT; None means REMOVE_UNTIMED
        self._last_untimed = {}    # key -> (meta, data) last PUT, for resend after reconnect
        self._sent_untimed = set() # untimed keys the DataManager holds from us
        self._resend_all = False
        self._time = 0.0
        self._next_retry = 0.0
        self._senders = []         # weakrefs to live DMLinkSender filters
        self._pending = False
        self._observer_view = None
        self._colormaps = {}       # var name -> (lut proxy, observer tag)

    # -- configuration --
    def configure(self, host, port, project, state=''):
        host, port, project = str(host), int(port), str(project)
        state = str(state or '').strip() or default_state_name(project)
        if (host, port, project, state) == (self.host, self.port, self.project, self.state):
            return
        if self.project and project != self.project and self._last:
            print('DMLink: project changed from %s to %s; every DMLink Sender in this session '
                  'now writes to %s (one project per session)' % (self.project, project, project),
                  flush=True)
        self.host, self.port, self.project, self.state = host, port, project, state
        self._disconnect()
        self._next_retry = 0.0
        self._resend_all = True
        self._sent = set()
        self._sent_untimed = set()

    def register_sender(self, sender):
        self._senders = [w for w in self._senders if w() is not None]
        self._senders.append(weakref.ref(sender))

    # -- staging --
    # A timed item is written at the time ParaView shows (in a batch). An
    # untimed one has a single current version shown at every time (SPEC.md
    # 5.8): it is written once, and again only when it changes. A key can
    # switch between the two; the DataManager drops the other kind.
    def stage(self, key, meta, data, t=None, untimed=False):
        if untimed:
            self._staged.pop(key, None)
            self._last.pop(key, None)
            self._untimed[key] = (meta, data)
            self._last_untimed[key] = (meta, data)
        else:
            self._untimed.pop(key, None)
            self._last_untimed.pop(key, None)
            self._staged[key] = (meta, data)
            self._last[key] = (meta, data)
            if t is not None:
                self._time = float(t)
        self.request_flush()

    def stage_remove(self, key, t=None, untimed=False):
        if untimed:
            self._staged.pop(key, None)
            self._last.pop(key, None)
            self._untimed[key] = None
            self._last_untimed.pop(key, None)
        else:
            self._untimed.pop(key, None)
            self._last_untimed.pop(key, None)
            self._staged[key] = None
            self._last.pop(key, None)
            if t is not None:
                self._time = float(t)
        self.request_flush()

    def request_flush(self):
        if self._ensure_render_observer():
            self._pending = True
        else:
            self.flush()

    # -- sending --
    def _disconnect(self):
        if self._src is not None:
            self._src.close()
            self._src = None

    def _connect(self):
        if self._src is not None:
            return True
        now = time.time()
        if now < self._next_retry:
            return False
        if not self.project:
            self._next_retry = now + self.RETRY_SECONDS
            print('DMLink: keeping data until DMLink Domain has an Institution and a Project',
                  flush=True)
            return False
        try:
            self._src = DMSource(self.host, self.port, self.project, peer_name='ParaView DMLink',
                                 timeout=1.0, state=self.state)
            print('DMLink: connected to %s:%d, project %s, state %s'
                  % (self.host, self.port, self.project, self.state), flush=True)
            self._resend_all = True
            return True
        except (OSError, DMError) as exc:
            self._next_retry = now + self.RETRY_SECONDS
            print('DMLink: cannot reach DataManager at %s:%d (%s); keeping data, retrying in %ds'
                  % (self.host, self.port, exc, self.RETRY_SECONDS), flush=True)
            return False

    def _live_keys(self):
        """Item keys of senders that still exist in the pipeline. A deleted
        filter can outlive its proxy (VTK observers hold references), so
        senders are checked against the registered sources when possible."""
        registered = None
        try:
            import paraview.simple as pvs
            registered = set()
            for proxy in pvs.GetSources().values():
                try:
                    registered.add(id(proxy.GetClientSideObject()))
                except Exception:
                    pass
        except Exception:
            pass   # e.g. on a pvserver: fall back to object lifetime
        keys, alive = set(), []
        for w in self._senders:
            s = w()
            if s is None:
                continue
            if registered is not None and s._observer_done and id(s) not in registered:
                continue   # deleted from the pipeline
            alive.append(w)
            keys.add(s.item_key())
        self._senders = alive
        return keys

    def _removed_senders(self):
        live = self._live_keys()
        return any(k.startswith('KeyData/') and k not in live for k in self._sent | self._sent_untimed)

    def flush(self):
        """Closes the current batch and sends it, together with any batches
        queued while the DataManager was unreachable, in time order."""
        self._pending = False
        # Items whose sender was deleted or renamed are removed.
        live = self._live_keys()
        for key in list(self._sent | set(self._last)):
            if key.startswith('KeyData/') and key not in live:
                self._staged[key] = None
                self._last.pop(key, None)
                vis = 'Visibility/' + key[len('KeyData/'):]
                self._staged[vis] = None
                self._last.pop(vis, None)
        for key in list(self._sent_untimed | set(self._last_untimed)):
            if key.startswith('KeyData/') and key not in live:
                vis = 'Visibility/' + key[len('KeyData/'):]
                for k in (key, vis):
                    self._untimed[k] = None
                    self._last_untimed.pop(k, None)
        if self._staged:
            self._backlog.append((self._time, dict(self._staged)))
            self._staged.clear()
            self._trim_backlog()
        if not self._backlog and not self._resend_all and not self._untimed:
            return
        if not self._connect():
            return
        try:
            while self._backlog:
                t, batch = self._backlog[0]
                self._send_batch(t, batch)
                self._backlog.pop(0)
            if self._resend_all:
                # After a (re)connect: everything current, in case the
                # DataManager lost it. Unchanged items are dropped there.
                if self._last:
                    self._send_batch(self._time, dict(self._last))
                for key, v in self._last_untimed.items():
                    self._untimed.setdefault(key, v)
                self._resend_all = False
            self._send_untimed()
        except (OSError, DMError) as exc:
            print('DMLink: send failed (%s); will resend after reconnecting' % exc, flush=True)
            self._disconnect()
            self._resend_all = True

    def _send_batch(self, t, batch):
        # Dependencies first, then increasing size (SPEC.md 5.3 ordering).
        def order(kv):
            k, v = kv
            prio = 0 if k.split('/', 1)[0] in ('Colormap', 'Bounds', 'Visibility') else 1
            return (prio, len(v[1]) if v else 0)
        self._src.begin(t)
        for key, v in sorted(batch.items(), key=order):
            if v is None:
                self._src.remove(key)
            else:
                self._src.item(key, v[0], v[1])
        self._src.end()
        for k, v in batch.items():
            self._sent_untimed.discard(k)
            if v is None:
                self._sent.discard(k)
            else:
                self._sent.add(k)
        _log('batch t=%g: %d item(s)' % (t, len(batch)))

    def _send_untimed(self):
        # After the batches: a key that became untimed loses its timeline.
        def order(kv):
            k, v = kv
            return (0 if k.split('/', 1)[0] in ('Colormap', 'Visibility') else 1, len(v[1]) if v else 0)
        items = sorted(self._untimed.items(), key=order)
        for key, v in items:   # an OSError leaves the rest staged, for after reconnecting
            try:
                if v is None:
                    self._src.remove_untimed(key)
                    self._sent_untimed.discard(key)
                else:
                    self._src.put(key, v[0], v[1])
                    self._sent_untimed.add(key)
                    self._sent.discard(key)
            except DMError as exc:   # refused: report, don't retry
                print('DMLink: %s not stored: %s' % (key, exc), flush=True)
            if self._untimed.get(key, 0) is v:
                del self._untimed[key]
        if items:
            _log('untimed: %d item(s)' % len(items))

    def _trim_backlog(self):
        limit = float(os.environ.get('DMLINK_BACKLOG_MB', '1024')) * 1e6
        size = sum(len(v[1]) for _, b in self._backlog for v in b.values() if v)
        dropped = 0
        while len(self._backlog) > 1 and size > limit:
            _, b = self._backlog.pop(0)
            size -= sum(len(v[1]) for v in b.values() if v)
            dropped += 1
        if dropped:
            print('DMLink: DataManager unreachable; dropped %d oldest queued batch(es) '
                  '(DMLINK_BACKLOG_MB=%g)' % (dropped, limit / 1e6), flush=True)

    def _ensure_render_observer(self):
        """Installs a view EndEvent observer that flushes once per render.
        Returns False when there is no view (pvbatch, scripts): then every
        stage flushes immediately. The view can go away (closed, Edit > Reset
        Session, a state file loaded) while this manager lives on: then the
        observer goes on the current view."""
        try:
            import paraview.simple as pvs
            views = pvs.GetViews()
            if self._observer_view is not None:
                if any(v.SMProxy is self._observer_view for v in views):
                    return True
                self._observer_view = None   # its view is gone: it will never render again
            view = pvs.GetActiveView()
            if view is None:
                view = views[0] if views else None
            if view is None:
                return False
            self._observer_view = view.SMProxy

            def on_render_end(caller, event):
                # Also catches senders deleted or renamed since the last
                # render, which stage nothing themselves.
                if self._pending or self._removed_senders():
                    self.flush()

            view.AddObserver('EndEvent', on_render_end, 1.0)
            return True
        except Exception as exc:
            _log('no render observer (%s); sending immediately' % exc)
            return False

    # -- colormaps --
    def watch_colormap(self, var_name, lut):
        """Stages the colormap for var_name now and whenever the LUT changes.
        Untimed: a ParaView color map applies at every time."""
        if not var_name or lut is None:
            return
        try:
            self.stage('Colormap/' + var_name, {}, build_colormap(var_name, lut), untimed=True)
        except Exception as exc:
            print('DMLink: colormap for %s: %s' % (var_name, exc), flush=True)
            return
        old = self._colormaps.get(var_name)
        if old is not None:
            if old[0].SMProxy.GetGlobalIDAsString() == lut.SMProxy.GetGlobalIDAsString():
                return
            try:
                old[0].SMProxy.RemoveObserver(old[1])
            except Exception:
                pass

        def on_lut_modified(obj, event, vn=var_name, l=lut):
            try:
                self.stage('Colormap/' + vn, {}, build_colormap(vn, l), untimed=True)
            except Exception as exc:
                print('DMLink: colormap for %s: %s' % (vn, exc), flush=True)

        self._colormaps[var_name] = (lut, lut.SMProxy.AddObserver('ModifiedEvent', on_lut_modified))


_fallback_manager = None


def get_manager():
    """The session-global DMLinkManager (kept on paraview.servermanager)."""
    global _fallback_manager
    try:
        import paraview.servermanager as sm
        m = getattr(sm, '_dmlink_manager', None)
        if m is None or type(m).__name__ != 'DMLinkManager':
            sm._dmlink_manager = DMLinkManager()
        return sm._dmlink_manager
    except ImportError:
        if _fallback_manager is None:
            _fallback_manager = DMLinkManager()
        return _fallback_manager


def flush():
    """Sends anything staged now (for scripts that never render)."""
    get_manager().flush()


def _update_time(out_info):
    from vtkmodules.vtkCommonExecutionModel import vtkStreamingDemandDrivenPipeline as SDDP
    return out_info.Get(SDDP.UPDATE_TIME_STEP()) if out_info.Has(SDDP.UPDATE_TIME_STEP()) else 0.0


def _upstream_ids(proxy):
    """Global IDs of a proxy and every proxy feeding it (its inputs, theirs, ...)."""
    ids, stack = set(), [proxy.SMProxy]
    while stack:
        p = stack.pop()
        gid = p.GetGlobalIDAsString()
        if gid in ids:
            continue
        ids.add(gid)
        it = p.NewPropertyIterator()
        it.Begin()
        while not it.IsAtEnd():
            prop = it.GetProperty()
            if prop is not None and prop.IsA('vtkSMInputProperty'):
                for i in range(prop.GetNumberOfProxies()):
                    q = prop.GetProxy(i)
                    if q is not None:
                        stack.append(q)
            it.Next()
    return ids


def _animated_upstream(algo):
    """True if a track in ParaView's Animation View animates this filter or
    anything feeding it, or a Python cue (which may change anything) exists.
    None if that can't be told (no proxy for the filter)."""
    import paraview.simple as pvs
    _, proxy = _own_proxy(algo)
    if proxy is None:
        return None
    ids = _upstream_ids(proxy)
    for cue in pvs.GetAnimationScene().Cues:
        if cue.SMProxy.GetXMLName() == 'PythonAnimationCue':
            return True
        try:
            animated = cue.AnimatedProxy
        except AttributeError:
            continue
        if animated is not None and animated.SMProxy.GetGlobalIDAsString() in ids:
            return True
    return False


def _own_proxy(algo):
    import paraview.simple as pvs
    for (name, _id), proxy in pvs.GetSources().items():
        try:
            if proxy.GetClientSideObject() is algo:
                return name, proxy
        except Exception:
            pass
    return None, None


if _HAVE_PARAVIEW:

    class _PassThrough(VTKPythonAlgorithmBase):
        """Output = input, whatever its type."""

        def __init__(self):
            # inputType vtkDataObject: otherwise composite inputs are executed
            # block by block, and only the last block would be sent.
            super().__init__(nInputPorts=1, nOutputPorts=1, inputType='vtkDataObject')

        def FillOutputPortInformation(self, port, info):
            info.Set(vtk.vtkDataObject.DATA_TYPE_NAME(), "vtkDataObject")
            return 1

        def RequestDataObject(self, request, inInfo, outInfo):
            inp = inInfo[0].GetInformationObject(0).Get(vtk.vtkDataObject.DATA_OBJECT())
            if inp is None:
                return 1
            out = outInfo.GetInformationObject(0).Get(vtk.vtkDataObject.DATA_OBJECT())
            if out is None or out.GetClassName() != inp.GetClassName():
                outInfo.GetInformationObject(0).Set(vtk.vtkDataObject.DATA_OBJECT(), inp.NewInstance())
            return 1

        def _pass(self, inInfo, outInfo):
            inp = vtk.vtkDataObject.GetData(inInfo[0], 0)
            if inp is None:
                return None
            out = vtk.vtkDataObject.GetData(outInfo, 0)
            if out is None or out.GetClassName() != inp.GetClassName():
                # The input did not exist yet during RequestDataObject.
                out = inp.NewInstance()
                outInfo.GetInformationObject(0).Set(vtk.vtkDataObject.DATA_OBJECT(), out)
            out.ShallowCopy(inp)
            return inp

    @smproxy.filter(name="DMLinkDomain", label="DMLink Domain")
    @smhint.xml('<ShowInMenu category="DataManager"/>')
    @smproperty.input(name="Input", port_index=0)
    @smdomain.datatype(dataTypes=["vtkDataObject"])
    class DMLinkDomainFilter(_PassThrough):
        """Holds the DataManager address and project, and sends the domain
        bounds (Bounds/domain). Place it right after the reader."""

        def __init__(self):
            super().__init__()
            self._host, self._port = '127.0.0.1', DEFAULT_PORT
            self._institution, self._project, self._state = '', '', ''
            self._override = False
            self._range = [0.0, 1.0, 0.0, 1.0, 0.0, 1.0]

        def _configure(self):
            try:
                name = project_name(self._institution, self._project)
                if self._state:
                    check_state_name(self._state)
            except ValueError:
                return   # reported when the filter runs
            get_manager().configure(self._host, self._port, name, self._state)

        @smproperty.stringvector(name="Host", default_values="127.0.0.1")
        def SetHost(self, v):
            self._host = v or "127.0.0.1"
            self._configure()
            self.Modified()

        # Not "Port": paraview.simple proxies use .Port for the output port index.
        @smproperty.intvector(name="TCPPort", default_values=DEFAULT_PORT)
        def SetTCPPort(self, v):
            self._port = int(v)
            self._configure()
            self.Modified()

        @smproperty.stringvector(name="Institution", default_values="")
        @smdomain.xml('<Documentation>Required. Institution that owns the project, '
                      'e.g. TACC. The store holds it as Institution/Project.</Documentation>')
        def SetInstitution(self, v):
            self._institution = v
            self._configure()
            self.Modified()

        @smproperty.stringvector(name="Project", default_values="")
        @smdomain.xml('<Documentation>Required. Project to write in the DataManager store, '
                      'e.g. Run1. One writer per project.</Documentation>')
        def SetProject(self, v):
            self._project = v
            self._configure()
            self.Modified()

        @smproperty.stringvector(name="State", default_values="")
        @smdomain.xml('<Documentation>Optional. DataManager state that shows this project, '
                      'e.g. Demo. Empty: Institution-Project. Created if it does not exist, '
                      'with this project added to its data.</Documentation>')
        def SetState(self, v):
            self._state = str(v or '').strip()
            self._configure()
            self.Modified()

        @smproperty.intvector(name="OverrideBounds", default_values=0)
        @smdomain.xml('<BooleanDomain name="bool"/>')
        def SetOverrideBounds(self, v):
            self._override = bool(v)
            self.Modified()

        @smproperty.doublevector(name="XRange", default_values=[0.0, 1.0])
        def SetXRange(self, a, b):
            self._range[0:2] = [float(a), float(b)]
            self.Modified()

        @smproperty.doublevector(name="YRange", default_values=[0.0, 1.0])
        def SetYRange(self, a, b):
            self._range[2:4] = [float(a), float(b)]
            self.Modified()

        @smproperty.doublevector(name="ZRange", default_values=[0.0, 1.0])
        def SetZRange(self, a, b):
            self._range[4:6] = [float(a), float(b)]
            self.Modified()

        def RequestInformation(self, request, inInfo, outInfo):
            from vtkmodules.vtkCommonExecutionModel import vtkStreamingDemandDrivenPipeline as SDDP
            i, o = inInfo[0].GetInformationObject(0), outInfo.GetInformationObject(0)
            if i.Has(SDDP.WHOLE_EXTENT()):
                o.Set(SDDP.WHOLE_EXTENT(), i.Get(SDDP.WHOLE_EXTENT()), 6)
            return 1

        def RequestUpdateExtent(self, request, inInfo, outInfo):
            from vtkmodules.vtkCommonExecutionModel import vtkStreamingDemandDrivenPipeline as SDDP
            i, o = inInfo[0].GetInformationObject(0), outInfo.GetInformationObject(0)
            if o.Has(SDDP.UPDATE_EXTENT()):
                i.Set(SDDP.UPDATE_EXTENT(), o.Get(SDDP.UPDATE_EXTENT()), 6)
            return 1

        def RequestData(self, request, inInfo, outInfo):
            inp = self._pass(inInfo, outInfo)
            if inp is None:
                return 1
            try:
                project_name(self._institution, self._project)
                if self._state:
                    check_state_name(self._state)
            except ValueError as exc:
                print('DMLink Domain: %s' % exc, flush=True)
                return 0
            self._configure()
            b = tuple(self._range) if self._override else inp.GetBounds()
            get_manager().stage('Bounds/domain', {}, struct.pack('<6f', *b),
                                t=_update_time(outInfo.GetInformationObject(0)))
            return 1

    @smproxy.filter(name="DMLinkSender", label="DMLink Sender")
    @smhint.xml('<ShowInMenu category="DataManager"/>')
    @smproperty.input(name="Input", port_index=0)
    @smdomain.datatype(dataTypes=["vtkDataObject"])
    class DMLinkSenderFilter(_PassThrough):
        """Sends its input as one KeyData item on every update. The item is
        named after ItemName, or after the input's pipeline name."""

        def __init__(self):
            super().__init__()
            self._name = ''
            self._auto_name = None
            self._normals = True
            self._arrays = vtk.vtkDataArraySelection()
            me = weakref.ref(self)   # no reference cycle through the VTK observer
            self._arrays.AddObserver('ModifiedEvent', lambda *a: me() and me().Modified())
            self._last_input = None
            self._display = None
            self._observer_done = False
            self._time_mode = 0       # 0 Auto, 1 Timed, 2 Static
            self._untimed = False     # how the item is being sent
            self._visible = True
            self._checking = False
            get_manager().register_sender(self)

        @smproperty.stringvector(name="ItemName", default_values="")
        @smdomain.xml('<Documentation>Name of the item in the DataManager. '
                      'Empty: the name of this filter\'s input in the pipeline.</Documentation>')
        def SetItemName(self, v):
            self._name = (v or "").strip()
            self.Modified()

        @smproperty.dataarrayselection(name="Arrays")
        def GetArrays(self):
            return self._arrays

        @smproperty.intvector(name="ComputeNormals", default_values=1)
        @smdomain.xml('<BooleanDomain name="bool"/>')
        def SetComputeNormals(self, v):
            self._normals = bool(v)
            self.Modified()

        @smproperty.intvector(name="TimeMode", label="Time", default_values=0)
        @smdomain.xml('<EnumerationDomain name="enum">'
                      '<Entry value="0" text="Auto"/><Entry value="1" text="Timed"/>'
                      '<Entry value="2" text="Static"/></EnumerationDomain>'
                      '<Documentation>Timed: the item is written at the time ParaView shows, '
                      'and Unity shows it from that time until the next version. Static: '
                      'the item has no time; it is sent once, again only when it changes, '
                      'and is shown at every time. Auto: timed if the input has timesteps or '
                      'is animated in the Animation View, otherwise static. A script that '
                      'changes properties over time itself: choose Timed.</Documentation>')
        def SetTimeMode(self, v):
            self._time_mode = int(v)
            self.Modified()

        def _is_untimed(self, in_info):
            """Whether the item goes untimed (SPEC.md 5.8), per TimeMode."""
            if self._time_mode == 1:
                return False
            if self._time_mode == 2:
                return True
            from vtkmodules.vtkCommonExecutionModel import vtkStreamingDemandDrivenPipeline as SDDP
            if in_info is not None and (in_info.Has(SDDP.TIME_STEPS()) or in_info.Has(SDDP.TIME_RANGE())):
                return False
            if self._checking:
                return self._untimed
            self._checking = True   # paraview.simple calls can re-enter RequestData
            try:
                animated = _animated_upstream(self)
            except Exception as exc:
                print('DMLink: cannot tell whether %s is animated (%s); sending it timed'
                      % (self.item_name(), exc), flush=True)
                animated = None
            finally:
                self._checking = False
            return animated is False

        def _stage_visibility(self):
            get_manager().stage('Visibility/' + self.item_name(), {},
                                struct.pack('<B', self._visible), untimed=self._untimed)

        def item_name(self):
            return self._name or self._auto_name or 'Item'

        def item_key(self):
            return 'KeyData/' + self.item_name()

        def _update_array_list(self, data):
            names = set()
            datasets = []
            if hasattr(data, 'GetPointData'):
                datasets = [data]
            elif hasattr(data, 'NewIterator'):
                it = data.NewIterator()
                it.InitTraversal()
                while not it.IsDoneWithTraversal():
                    datasets.append(it.GetCurrentDataObject())
                    it.GoToNextItem()
            for attrs in [a for d in datasets if hasattr(d, 'GetPointData')
                          for a in (d.GetPointData(), d.GetCellData())]:
                for i in range(attrs.GetNumberOfArrays()):
                    a = attrs.GetArray(i)
                    if a is not None and a.GetName() and not a.GetName().startswith('vtk') \
                            and a.GetNumberOfComponents() in (1, 3):
                        names.add(a.GetName())
            for i in reversed(range(self._arrays.GetNumberOfArrays())):
                n = self._arrays.GetArrayName(i)
                if n not in names:
                    self._arrays.RemoveArrayByName(n)   # gone from the input
            for n in sorted(names):
                if not self._arrays.ArrayExists(n):
                    self._arrays.AddArray(n)   # new arrays are enabled: default is "all"

        def _color_by(self):
            if self._display is None:
                return '', None
            try:
                arr = self._display.ColorArrayName
                name = arr[1] if arr and len(arr) > 1 else ''
                return name, (self._display.LookupTable if name else None)
            except Exception:
                return '', None

        def _send(self, data, t=None, untimed=None):
            mgr = get_manager()
            if untimed is not None and untimed != self._untimed:
                self._untimed = untimed
                if self._observer_done:
                    self._stage_visibility()   # its Visibility goes the same way
            color, lut = self._color_by()
            try:
                # Arrays not in the list (e.g. created during conversion) are sent.
                sel = self._arrays
                enabled = lambda n: not sel.ArrayExists(n) or bool(sel.ArrayIsEnabled(n))
                item = build_keydata(data, enabled, color, self._normals)
            except Exception as exc:
                print('DMLink: cannot convert %s: %s' % (self.item_name(), exc), flush=True)
                return
            if item is None:
                # Empty output: absent at this time (timed) or removed (untimed).
                mgr.stage_remove(self.item_key(), t, untimed=self._untimed)
                return
            if color:
                mgr.watch_colormap(color, lut)
            mgr.stage(self.item_key(), item[0], item[1], t, untimed=self._untimed)

        def _ensure_display_observer(self):
            """Finds this filter's proxy and display once, to name the item
            after the input and follow visibility and color-by changes."""
            if self._observer_done:
                return
            self._observer_done = True   # before any pvs call: they can re-enter RequestData
            try:
                import paraview.simple as pvs
                name, proxy = _own_proxy(self)
                if proxy is None:
                    return
                try:
                    inp = proxy.Input
                    in_name = [n for (n, _), p in pvs.GetSources().items() if p == inp]
                    self._auto_name = in_name[0] if in_name else name
                except Exception:
                    self._auto_name = name
                view = pvs.GetActiveView() or (pvs.GetViews() or [None])[0]
                if view is None:
                    return
                display = pvs.GetDisplayProperties(proxy, view)
                if display is None:
                    return
                self._display = display
                state = {'color': self._color_by()[0]}
                self._visible = bool(display.Visibility)
                self._stage_visibility()

                def on_display_modified(obj, event):
                    try:
                        visible = bool(display.Visibility)
                        if visible != self._visible:
                            self._visible = visible
                            self._stage_visibility()
                        color = self._color_by()[0]
                        if color != state['color'] and self._last_input is not None:
                            # The pipeline cannot be re-run inside an observer; resend from cache.
                            state['color'] = color
                            self._send(self._last_input)
                    except Exception as exc:
                        print('DMLink: display observer: %s' % exc, flush=True)

                display.SMProxy.AddObserver('ModifiedEvent', on_display_modified)
            except Exception as exc:
                print('DMLink: no display observer for %s: %s' % (self.item_name(), exc), flush=True)

        def RequestData(self, request, inInfo, outInfo):
            inp = self._pass(inInfo, outInfo)
            if inp is None:
                return 1
            self._last_input = inp.NewInstance()
            self._last_input.ShallowCopy(inp)
            self._update_array_list(inp)
            untimed = self._is_untimed(inInfo[0].GetInformationObject(0))
            if not self._observer_done:
                self._untimed = untimed   # so the first Visibility goes the same way
            self._ensure_display_observer()
            self._send(inp, _update_time(outInfo.GetInformationObject(0)), untimed)
            return 1


# =====================================================================
# Command line: stream an ABR media project into a DataManager
# =====================================================================

def read_abr_project(project_dir):
    """{time: [(key, meta, data_bytes), ...]} for an ABR media project, one
    entry per stored version (static items at time 0)."""
    import glob
    import re
    tstep = re.compile(r'^(.*?)-(-?[0-9]+(?:\.[0-9]+)?)$')
    by_time = {}
    for type_dir in sorted(glob.glob(os.path.join(project_dir, '*'))):
        if not os.path.isdir(type_dir) or os.path.basename(type_dir).startswith('.'):
            continue
        type_name = os.path.basename(type_dir)
        timed = set()
        for path in sorted(glob.glob(os.path.join(type_dir, '*.tstep'))):
            m = tstep.match(os.path.basename(path)[:-6])
            if not m:
                continue
            with open(path) as f:
                meta = json.load(f)
            if meta.get('dm_absent'):
                continue
            t = meta.pop('dm_time', float(m.group(2)))
            meta.pop('dm_hash', None)
            with open(path[:-6] + '.bin', 'rb') as f:
                data = f.read()
            by_time.setdefault(t, []).append(('%s/%s' % (type_name, m.group(1)), meta, data))
            timed.add(m.group(1))
        for path in sorted(glob.glob(os.path.join(type_dir, '*.json'))):
            name = os.path.basename(path)[:-5]
            if name in timed or not os.path.exists(path[:-5] + '.bin'):
                continue
            with open(path) as f:
                meta = json.load(f)
            with open(path[:-5] + '.bin', 'rb') as f:
                data = f.read()
            by_time.setdefault(0.0, []).append(('%s/%s' % (type_name, name), meta, data))
    return by_time


def main():
    import argparse
    ap = argparse.ArgumentParser(description='Stream an ABR media project into a DataManager.')
    ap.add_argument('--host', default='127.0.0.1')
    ap.add_argument('--port', type=int, default=DEFAULT_PORT)
    ap.add_argument('--institution', required=True, help='institution that owns the project, e.g. GDA')
    ap.add_argument('--project', required=True, help='project to write, e.g. live')
    ap.add_argument('--state', default='', help='DataManager state to show it in (default Institution-Project)')
    ap.add_argument('--from-abr', required=True, help='ABR project dir (contains KeyData/)')
    ap.add_argument('--delay', type=float, default=0.0, help='seconds between batches')
    args = ap.parse_args()
    try:
        project = project_name(args.institution, args.project)
        state = check_state_name(args.state or default_state_name(project))
    except ValueError as exc:
        ap.error(str(exc))

    by_time = read_abr_project(args.from_abr)
    src = DMSource(args.host, args.port, project, peer_name='DMLink.py', state=state)
    total, t0 = 0, time.time()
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
