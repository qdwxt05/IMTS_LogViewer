"""Read-only data model for the Line 4 visualizer."""
from __future__ import annotations

import csv
import math
import struct
from array import array
from collections import Counter
from dataclasses import dataclass, field
from itertools import groupby, repeat
from pathlib import Path
from typing import Callable

if __package__:
    from . import decoder as d
    from .viewer_preview import BASE, Index, display_runs
    from .export_logs import Planned, SAMPLE_COLUMNS, all_inputs, plan_segments
else:
    import decoder as d
    from viewer_preview import BASE, Index, display_runs
    from export_logs import Planned, SAMPLE_COLUMNS, all_inputs, plan_segments

FIELDS = {name: (offset, struct.Struct('<' + code)) for offset, code, name in d.FIELDS}


@dataclass(frozen=True)
class Channel:
    key: str
    label: str
    field: str
    group: str
    discrete: bool = False
    selector: tuple[str, int] | None = None
    require_payload: bool = False


PDO = tuple(Channel(f'pdo:{bank}:{i}', f'线体 {bank + 1} · PDO[{i}]',
                    f'arnPDOActPosition[{i}]', f'线体 {bank + 1}')
            for bank in range(2) for i in range(30))


FIELD_LABELS = {
    'nMoverId': '动子 ID', 'nCurDrvID': '当前驱动 ID', 'nLastDrvID': '上一驱动 ID',
    'nNextDrvID': '下一驱动 ID', 'nRunState': '运行状态字', 'nCuPos': '实际位置',
    'nTarVelocity': '目标速度（原始）', 'nCuVelocity': '实际速度（原始）', 'fPrePos': '轨迹位置',
    'nStep': '步号', 'bSafeSignal': '安全信号', 'bProcessComplete': '加工完成',
    'bMoverArrived': '动子到位', 'bDepartureEnable': '发车使能', 'bMoverExitSta': '离开标志（原始）',
    'nCuMoverId': '当前动子 ID', 'nTempCurMoverID': '临时动子 ID', 'nStationID': '工位 ID',
    'nTargetStationID': '目标工位 ID', 'nTempTargetStaID': '临时目标工位 ID',
    'bRequestEnter': '请求进入', 'bAllowEnter': '允许进入', 'bMoverEnterLine': '进入标志',
    'nTempTarId': '临时目标 ID', 'nFirstMoverId': '首动子 ID', 'nImportID': '入口 ID',
    'bRequestExit_raw_unreliable': '出口请求（原始值，不作独立请求）', 'bAllowExit': '允许出去',
    'bMoverExitLine': '出线标志（非确认）', 'nExportID': '出口 ID',
}
DEVICE_LAYOUTS = {'mover': ('动子', d._MOVER), 'station': ('工位', d._STATION)}
CONTINUOUS_FIELDS = {'nCuPos', 'fPrePos', 'nCuVelocity', 'nTarVelocity'}
DEFAULT_ORDER = {
    'mover': ('nCuPos', 'fPrePos', 'nRunState', 'nCurDrvID'),
    'station': ('nStep', 'bSafeSignal', 'bProcessComplete', 'bMoverArrived', 'bDepartureEnable',
                'bMoverExitSta', 'nCuMoverId'),
    'entry': ('nStep', 'bRequestEnter', 'bAllowEnter', 'bMoverEnterLine', 'nFirstMoverId', 'nTargetStationID'),
    'exit': ('nStep', 'bAllowExit', 'bMoverExitLine', 'nFirstMoverId', 'nCuMoverId'),
}


def field_order(kind, layout):
    return dict.fromkeys((*DEFAULT_ORDER[kind], *(name for _, _, name in layout)))


def device_channels(kind, ident):
    group, layout = DEVICE_LAYOUTS[kind]
    return tuple(Channel(f'{kind}:{ident}:{name}', f'{group} {ident} · {FIELD_LABELS[name]}', name,
                         group, name not in CONTINUOUS_FIELDS, (kind, ident))
                 for name in field_order(kind, layout))


def mover_channels(mid: int):
    return device_channels('mover', mid)


def station_channels(sid: int):
    return device_channels('station', sid)


def raw_slot_channels(kind, bank, slot):
    if bank not in (0, 1) or not 0 <= slot < 8:
        return ()
    title, layout = DEVICE_LAYOUTS[kind]
    group = f'线体 {bank + 1} · {title}原始槽'
    prefix = f'line{bank * 3}_{kind}{slot}_'
    # Put the slot ID first so the stored values can be interpreted alongside it.
    return tuple(Channel(prefix + name, f'线体 {bank + 1} {title}槽 {slot} · {FIELD_LABELS[name]}',
                         prefix + name, group, name not in CONTINUOUS_FIELDS)
                 for _, _, name in sorted(layout, key=lambda item: item[2] not in ('nMoverId', 'nStationID')))


def io_channels(kind: str, i: int):
    if not 0 <= i < 3:
        return ()
    if kind == 'enter':
        title, prefix, fields = '入口', 'entry', field_order('entry', d._ENTER)
    elif kind == 'exit':
        title, prefix = '出口', 'exit'
        fields = field_order('exit', d._EXIT)
    else:
        return ()
    channels = []
    for name in fields:
        key = f'{prefix}{i}_{name}'
        label = FIELD_LABELS[name]
        if key in d.RAW_IO_FIELDS and name != 'bRequestExit_raw_unreliable':
            label += '（原始字节）'
        channels.append(Channel(key, f'{title} {i} · {label}', name, title, True))
    return tuple(channels)


AUXILIARY = (
    *(Channel(f'line{line}_count', f'线体 {bank} · 动子数量', f'line{line}_count', '线体与通讯', True)
      for bank, line in enumerate((0, 3), 1)),
    *(Channel(f'comm_{side}{i}', f'{label}[{i}]', f'comm_{side}{i}', '线体与通讯', True)
      for side, label in (('to_plc', '发往 PLC'), ('from_plc', '来自 PLC')) for i in range(4)),
)


SYSTEM = tuple(Channel('sys_' + f, label, f, '系统', True) for f, label in
               [('nSysErrorCode', '系统错误码'), ('nDriveErrorCode', '驱动错误码'),
                ('nAxisErrorID', '错误轴 ID'), ('nDriverErrorID', '错误驱动 ID')])


# Activity is evaluated on exactly the valid samples used by the trend.
_IO_SLOT_KEYS = tuple((kind, i) for kind in ('enter', 'exit') for i in range(3))
_IO_ID_KEYS = tuple(f'{"entry" if kind == "enter" else "exit"}{i}_'
                    f'{"nImportID" if kind == "enter" else "nExportID"}' for kind, i in _IO_SLOT_KEYS)
_IO_NAMES = {'enter': '入口', 'exit': '出口'}
_DEVICE_SLOTS = tuple((kind, line, slot, f'line{line}_{kind}{slot}_', tuple(name for _, _, name in layout))
                      for line in (0, 3) for kind, (_, layout) in DEVICE_LAYOUTS.items() for slot in range(8))
_DEVICE_LIMIT = {'mover': 128, 'station': 63}


def _device_id_field(kind):
    return 'nMoverId' if kind == 'mover' else 'nStationID'


def _eligible_id(kind, ident, line, slot):
    # Spare station slots duplicate station 0; only its known slot is logical.
    return 0 < ident <= _DEVICE_LIMIT[kind] or (kind, ident, line, slot) == ('station', 0, 0, 0)


def _id_reader():
    positions = [(FIELDS[prefix + _device_id_field(kind)][0], i)
                 for i, (kind, _, _, prefix, _) in enumerate(_DEVICE_SLOTS)]
    positions.extend((FIELDS[key][0], len(_DEVICE_SLOTS) + i) for i, key in enumerate(_IO_ID_KEYS))
    fmt, end, order = ['<'], 0, []
    for off, i in sorted(positions):
        fmt.extend((f'{off-end}x', 'h'))
        end = off + 2
        order.append(i)
    fmt.append(f'{d.ROW_SIZE-end}x')
    return struct.Struct(''.join(fmt)), tuple(order.index(i) for i in range(len(order)))


_ID_READER, _ID_COLUMNS = _id_reader()
_PDO_FIELD_KEYS = {f'line{b*3}_pdo{i:02d}': f'pdo:{b}:{i}' for b in range(2) for i in range(30)}
_IO_PREFIXES = tuple(key.partition('_')[0] for key in _IO_ID_KEYS)
_IO_BOUNDS = {prefix: (min(off for key, (off, _) in FIELDS.items() if key.startswith(prefix + '_')), 14)
              for prefix in _IO_PREFIXES}
_ZERO_STATION = (min(off for key, (off, _) in FIELDS.items() if key.startswith('line0_station0_')),
                 FIELDS['line0_station1_bMoverArrived'][0] - FIELDS['line0_station0_bMoverArrived'][0])



@dataclass(frozen=True)
class VariableDirectory:
    keys: frozenset[str] = frozenset()
    io_ids: tuple[frozenset[int], ...] = (frozenset(),) * len(_IO_SLOT_KEYS)

    observed_devices: frozenset[tuple[str, int]] = frozenset()
    observed_io: tuple[frozenset[int], ...] = (frozenset(),) * len(_IO_SLOT_KEYS)

    def io_label(self, kind, slot):
        i = _IO_SLOT_KEYS.index((kind, slot))
        ids = self.io_ids[i]
        label = f'{_IO_NAMES[kind]} ' + ('/'.join(map(str, sorted(ids))) if ids else str(slot))
        shared = any(ids & values for j, values in enumerate(self.io_ids) if i != j and _IO_SLOT_KEYS[j][0] == kind)
        return label + (f'（槽 {slot}）' if shared or ids and ids != {slot} else '')

    def channel(self, ch):
        if ch.key.startswith(('entry', 'exit')):
            kind, slot = ('enter', int(ch.key[5])) if ch.key.startswith('entry') else ('exit', int(ch.key[4]))
            return Channel(ch.key, f'{self.io_label(kind, slot)} · {ch.label.partition(" · ")[2]}',
                           ch.field, ch.group, ch.discrete, ch.selector)
        return ch


def _index_activity(data, first, last):
    end = last * d.ROW_SIZE
    start = (first - 1) * d.ROW_SIZE

    def nonzero(key, lo, hi):
        pos, read = FIELDS[key]
        # Strided byte checks run in C. Doubles need a numeric check to exclude
        # NaNs, infinities and negative zero, just as plotting does.
        is_float = read.format == '<d'
        width = read.size - is_float
        nonzero_bytes = any(data[lo+pos+j:hi:d.ROW_SIZE].strip(b'\0') for j in range(width))
        if not is_float:
            return nonzero_bytes
        if not nonzero_bytes and not data[lo+pos+7:hi:d.ROW_SIZE].strip(b'\0\x80'):
            return False
        return any(v != 0 and math.isfinite(v) for (v,) in
                   (read.unpack_from(data, off+pos) for off in range(lo, hi, d.ROW_SIZE)))

    raw = {key for key in FIELDS if nonzero(key, start, end)}
    active = {_PDO_FIELD_KEYS.get(key, key) for key in raw}
    # A zero ID still identifies a populated route slot. Do not expose an
    # ID for an entirely zero-filled slot with no evidence of recording.
    occupied_io = {key.partition('_')[0] for key in raw if key.startswith(('entry', 'exit'))}
    active.update(key for key in _IO_ID_KEYS if key.partition('_')[0] in occupied_io)
    candidates = [tuple((name, prefix + name) for name in names if prefix + name in raw)
                  for _, _, _, prefix, names in _DEVICE_SLOTS]
    io = [set() for _ in _IO_SLOT_KEYS]
    observed_io = [set() for _ in _IO_SLOT_KEYS]
    observed_devices = set()

    def has_payload(bounds, lo, hi):
        start, length = bounds
        return any(data[lo+pos:hi:d.ROW_SIZE].strip(b'\0') for pos in range(start, start+length))

    rows = _ID_READER.iter_unpack(memoryview(data)[start:end])
    lo = start
    for signature, group in groupby(rows):
        hi = lo + sum(1 for _ in group) * d.ROW_SIZE
        identities = set()
        for i, (kind, line, slot, _, _) in enumerate(_DEVICE_SLOTS):
            ident = signature[_ID_COLUMNS[i]]
            identity = kind, ident
            if identity in identities or not _eligible_id(kind, ident, line, slot):
                continue
            identities.add(identity)
            if identity not in observed_devices and (identity != ('station', 0) or has_payload(_ZERO_STATION, lo, hi)):
                observed_devices.add(identity)
            for name, raw_key in candidates[i]:
                key = f'{kind}:{ident}:{name}'
                if key not in active and (lo == start and hi == end or nonzero(raw_key, lo, hi)):
                    active.add(key)
        for i, values in enumerate(io):
            ident = signature[_ID_COLUMNS[len(_DEVICE_SLOTS)+i]]
            values.add(ident)
            prefix = _IO_PREFIXES[i]
            if (ident not in observed_io[i] and prefix in occupied_io
                    and (ident != 0 or has_payload(_IO_BOUNDS[prefix], lo, hi))):
                observed_io[i].add(ident)
        lo = hi
    return VariableDirectory(frozenset(active), tuple(map(frozenset, io)),
                             frozenset(observed_devices), tuple(map(frozenset, observed_io)))


@dataclass(frozen=True)
class Catalog:
    path: Path
    scans: tuple[d.Scan, ...]
    plans: tuple[Planned, ...]
    issues: tuple[d.Issue, ...]
    period_ms: int | None = None
    manual_period: bool = False
    activity: dict[int, VariableDirectory] = field(default_factory=dict)

    def directory(self, scope):
        keys = set()
        io = [set() for _ in _IO_SLOT_KEYS]
        observed_io = [set() for _ in _IO_SLOT_KEYS]
        observed_devices = set()
        for plan in source_plans(self, scope):
            if (item := self.activity.get(plan.id)) is not None:
                keys.update(item.keys)
                for ids, recorded in zip(io, item.io_ids):
                    ids.update(recorded)
                for ids, recorded in zip(observed_io, item.observed_io):
                    ids.update(recorded)
                observed_devices.update(item.observed_devices)
        return VariableDirectory(frozenset(keys), tuple(map(frozenset, io)),
                                 frozenset(observed_devices), tuple(map(frozenset, observed_io)))

    @property
    def snapshots(self):
        return tuple(sorted({p.scan.path.name for p in self.plans
                             if p.scan.kind == 'log' and p.segment.status == 'data'}, key=str.casefold))


def estimate_period(scans):
    """Vote with complete second intervals; reject competing stable periods."""
    estimates = {}
    for kind in ('rec', 'log'):
        votes = Counter()
        measurements = 0
        for scan in scans:
            if scan.kind != kind:
                continue
            for cycles, count in scan.second_cycles:
                measurements += count
                period = round(1000 / cycles)
                if 1 <= period <= 1000 and abs(cycles - 1000 / period) <= 1.01:
                    votes[period] += count
        best = votes.most_common(2)
        if len(best) > 1 and best[1][1] >= 3:
            return None
        if best and best[0][1] >= 3 and best[0][1] >= .9 * measurements:
            estimates[kind] = best[0][0]
        elif measurements >= 3 and kind == 'rec':
            return None  # Cannot use a snapshot to override conflicting rec evidence.
    if len(set(estimates.values())) > 1:
        return None
    return estimates.get('rec', estimates.get('log'))


def catalog(path: Path, progress: Callable[[str], None] = lambda _: None, *, period_ms: int | None = None):
    if period_ms is not None and (not isinstance(period_ms, int) or not 1 <= period_ms <= 1000):
        raise ValueError('扫描周期必须是 1–1000 之间的整数毫秒。')
    path = Path(path).resolve()
    if not path.exists():
        raise ValueError(f'输入路径不存在：{path}')
    if path.is_file() and not d.LOG_NAME.fullmatch(path.name):
        raise ValueError('请选择 rec_编号.txt 或 log_编号.txt。')
    paths = all_inputs(path)
    if not paths:
        raise ValueError('未找到 rec_编号.txt 或 log_编号.txt。')
    scans = []
    for i, f in enumerate(paths, 1):
        progress(f'扫描 {i}/{len(paths)}：{f.name}')
        scans.append(d.scan_file(f, period_ms))
    measured = estimate_period(scans) if period_ms is None else period_ms
    if period_ms is None and measured is not None:
        for i, scan in enumerate(scans):
            progress(f'按 {measured} ms 校验 {i+1}/{len(scans)}：{scan.path.name}')
            if scan.sha256:
                scans[i] = d.scan_file(scan.path, measured, verified=scan)
    plans, issues = plan_segments(scans, measured)
    # Read and release one volume at a time. Build the directory in the same
    # background job instead of rescanning on each picker or source change.
    by_file = {}
    for plan in plans:
        if plan.segment.status == 'data':
            by_file.setdefault(plan.scan.path, []).append(plan)
    activity = {}
    for i, file_plans in enumerate(by_file.values(), 1):
        scan = file_plans[0].scan
        progress(f'建立变量目录 {i}/{len(by_file)}：{scan.path.name}')
        data = d.read_verified(scan)
        for plan in file_plans:
            activity[plan.id] = _index_activity(data, plan.segment.first, plan.segment.last)
    return Catalog(path, tuple(scans), tuple(plans), tuple(issues), measured, period_ms is not None, activity)


@dataclass(frozen=True)
class Scope:
    kind: str
    file: str | None = None


@dataclass(frozen=True, slots=True)
class ConstantTrace:
    """An entire verified block with the same value (including missing)."""
    length: int
    value: float

    def __len__(self):
        return self.length

    def __iter__(self):
        return repeat(self.value, self.length)

    def __getitem__(self, index):
        if -self.length <= index < self.length:
            return self.value
        raise IndexError(index)

    @property
    def nbytes(self):
        return 96  # Conservative accounting for a Python instance and scalar.

    def runs(self, _values, left, right, _width):
        if right <= left or not math.isfinite(self.value):
            return []
        return [[(left, self.value)] + ([(right - 1, self.value)] if right - left > 1 else [])]


def compact_trace(values):
    head = values[0]
    if (values.count(head) == len(values) if math.isfinite(head)
            else not any(map(math.isfinite, values))):
        return ConstantTrace(len(values), head)
    return values


@dataclass(frozen=True)
class Block:
    plan: Planned
    start: int
    count: int
    seconds: array
    millis: array
    values: tuple[array | ConstantTrace, ...]
    group: str
    step: int = d.PERIOD_MS
    previews: tuple[Index | ConstantTrace | None, ...] = ()

    @property
    def end(self):
        return self.start + (self.count - 1) * self.step


@dataclass(frozen=True)
class View:
    scope: Scope
    channels: tuple[Channel, ...]
    blocks: tuple[Block, ...]
    period_ms: int | None = d.PERIOD_MS

    @property
    def step(self):
        return self.period_ms or 1

    @property
    def count(self):
        return sum(b.count for b in self.blocks)

    @property
    def bounds(self):
        return ((min(b.start for b in self.blocks), max(b.end for b in self.blocks))
                if self.blocks else (0, 0))


def readers(channels):
    fixed, ids = [], {}
    for index, c in enumerate(channels):
        if c.selector:
            ids.setdefault((*c.selector, c.require_payload), []).append((index, c.field))
        else:
            key = c.key
            if key.startswith('pdo:'):
                _, bank, slot = key.split(':')
                key = f'line{int(bank) * 3}_pdo{int(slot):02d}'
            off, obj = FIELDS[key]
            fixed.append((index, off, obj))
    selectors = []
    for (kind, wanted, require_payload), selections in ids.items():
        channel_indices = tuple(i for i, _ in selections)
        if kind == 'mover' and wanted <= 0:
            # Empty mover slots can retain measurements from a previous sample.
            selectors.append((wanted, (), channel_indices))
            continue
        if kind in _IO_BOUNDS:
            i = _IO_PREFIXES.index(kind)
            base, u = FIELDS[_IO_ID_KEYS[i]]
            selected = tuple((j, FIELDS[f'{kind}_{f}'][0], FIELDS[f'{kind}_{f}'][1].unpack_from)
                             for j, f in selections)
            selectors.append((wanted, [(base, u.unpack_from, selected,
                                        _IO_BOUNDS[kind] if require_payload else None)], channel_indices))
            continue
        tag = _device_id_field(kind)
        slots = []
        for line in (0, 3):
            for slot in range(8):
                p = f'line{line}_{kind}{slot}_'
                base, u = FIELDS[p + tag]
                # Known writers duplicate station 0 into spare slots. Preserve
                # an unambiguous logical station 0; raw view exposes all copies.
                if not _eligible_id(kind, wanted, line, slot):
                    continue
                slots.append((base, u.unpack_from, tuple((i, FIELDS[p + f][0], FIELDS[p + f][1].unpack_from)
                                                          for i, f in selections),
                              _ZERO_STATION if require_payload else None))
        selectors.append((wanted, slots, channel_indices))
    # Decode only requested fixed fields (plus metadata) in one C-level row
    # unpack. Transpose one bounded volume at a time; never copy the whole log.
    columns = {}
    for i, offset, obj in sorted(fixed, key=lambda item: item[1]):
        columns.setdefault(offset, (obj, []))[1].append(i)
    fmt, end = ['<II'], 8
    targets = []
    for offset, (obj, indices) in columns.items():
        if offset > end:
            fmt.append(f'{offset - end}x')
        code = obj.format[-1]
        fmt.append(code)
        targets.append((tuple(indices), code == 'd'))
        end = offset + obj.size
    if end < d.ROW_SIZE:
        fmt.append(f'{d.ROW_SIZE - end}x')
    return struct.Struct(''.join(fmt)), targets, selectors


def source_plans(c, scope):
    sources = [p for p in c.plans if p.segment.status == 'data' and
               ((scope.kind == 'rec' and p.scan.kind == 'rec' and (scope.file is None or p.scan.path.name == scope.file))
                or (scope.kind == 'snap' and p.scan.kind == 'log' and p.scan.path.name == scope.file))]
    # For mixed/corrupt snapshots only the terminal continuous segment has a known
    # relative offset to the terminal row. Other valid segments stay in the catalog.
    if scope.kind == 'snap' and sources:
        sources = [max(sources, key=lambda p: p.segment.last)]
    return sources


VIEW_BYTES_LIMIT = 256 * 1024**2


def build_view(c: Catalog, scope: Scope, channels, progress: Callable[[str], None] = lambda _: None, *, compact=False):
    channels = tuple(channels)
    record, targets, selectors = readers(channels)
    dense = {i for indices, floating in targets if not floating for i in indices}
    sources = source_plans(c, scope)
    lengths = [p.segment.last - p.segment.first + 1 for p in sources]
    decode_count = max(lengths, default=0) if compact else sum(lengths)
    size_error = '所选曲线和日志范围过大；请选择一个文件再绘图。总 CSV 不受此限制。' if compact else (
        '所选曲线和日志范围过大；请减少变量数量，或选择一个文件再绘图。总 CSV 不受此限制。')
    if decode_count * (8 * len(channels) + 6) > VIEW_BYTES_LIMIT:
        raise ValueError(size_error)
    retained_bytes = 0
    loaded = {}
    blocks = []
    step = c.period_ms or 1
    sample_origins = {}
    next_sample = 0
    for idx, p in enumerate(sources, 1):
        progress(f'读取趋势 {idx}/{len(sources)}：{p.scan.path.name}')
        if p.scan.path not in loaded:
            loaded[p.scan.path] = d.read_verified(p.scan)
        data = loaded[p.scan.path]
        if not any(q.scan.path == p.scan.path for q in sources[idx:]):
            del loaded[p.scan.path]
        seg = p.segment
        first_byte, last_byte = (seg.first - 1) * d.ROW_SIZE, seg.last * d.ROW_SIZE
        columns = zip(*record.iter_unpack(memoryview(data)[first_byte:last_byte]))
        sec, ms = array('I', next(columns)), array('H', next(columns))
        values = [None] * len(channels)
        nan = math.nan
        for (indices, floating), column in zip(targets, columns):
            vals = array('d', (v if math.isfinite(v) else nan for v in column) if floating else column)
            for i in indices:
                values[i] = vals
        del columns
        if selectors:
            for _, _, indices in selectors:
                for i in indices:
                    values[i] = array('d')
            for b in range(first_byte, last_byte, d.ROW_SIZE):
                for wanted, slots, channel_indices in selectors:
                    for offset, id_at, selected, presence in slots:
                        if id_at(data, b + offset)[0] != wanted:
                            continue
                        if presence:
                            start, length = presence
                            if not data[b+start:b+start+length].strip(b'\0'):
                                continue
                        for i, pos, read in selected:
                            val = read(data, b + pos)[0]
                            values[i].append(val if math.isfinite(val) else nan)
                        break
                    else:
                        for i in channel_indices:
                            values[i].append(nan)
        if compact:
            values = [compact_trace(v) for v in values]
        previews = tuple(a if isinstance(a, ConstantTrace) else Index(a, dense=i in dense) if len(a) >= BASE else None
                         for i, a in enumerate(values))
        if compact:
            retained_bytes += len(sec) * 6 + sum(a.nbytes if isinstance(a, ConstantTrace) else len(a) * a.itemsize
                                                 for a in values)
            retained_bytes += sum(idx.nbytes for idx in previews if isinstance(idx, Index))
            if retained_bytes > VIEW_BYTES_LIMIT:
                raise ValueError(size_error)
        if scope.kind == 'snap':
            start = (seg.seq_first - seg.seq_last) * step
        elif c.period_ms is not None:
            start = p.origin_dt * 1000 + (seg.seq_first - p.origin) * step
        else:
            # Separate unknown-period groups by one empty sampling tick. Keep
            # actual per-row nSeq as metadata, even after overlap/reset.
            from_origin = seg.seq_first - p.origin
            start = sample_origins.setdefault(p.continuous_id, next_sample - from_origin) + from_origin
            next_sample = max(next_sample, start + seg.last - seg.first + 2)
        blocks.append(Block(p, start, seg.last - seg.first + 1, sec, ms, tuple(values), p.continuous_id, step, previews))
    return View(scope, channels, tuple(sorted(blocks, key=lambda b: (b.start, b.plan.id))), c.period_ms)


@dataclass(frozen=True)
class Hit:
    file: str
    row: int
    seq: int
    seconds: int
    ms_raw: int
    x: int
    group: str
    values: tuple[float, ...]
    segment: int


def hit_at(b: Block, i: int):
    s = b.plan.segment
    return Hit(b.plan.scan.path.name, s.first + i, s.seq_first + i, b.seconds[i], b.millis[i],
               b.start + i * b.step, b.group, tuple(v[i] for v in b.values), b.plan.id)


def nearest(view: View, x: float, tolerance: float):
    result = None
    distance = math.inf
    for b in view.blocks:
        i = max(0, min(b.count - 1, round((x - b.start) / b.step)))
        delta = abs(x - b.start - i * b.step)
        if delta <= tolerance and delta < distance:
            distance, result = delta, hit_at(b, i)
    return result


def window(b: Block, lo: float, hi: float):
    return (max(0, min(b.count, math.ceil((lo - b.start) / b.step))),
            max(0, min(b.count, math.floor((hi - b.start) / b.step) + 1)))


@dataclass(frozen=True)
class Event:
    hit: Hit
    channel: Channel
    previous: float
    value: float
    samples: int


def events(view: View, lo: float, hi: float, limit: int = 2000, *, include_continuous=False):
    """Report changes on non-PDO traces, with full observed run length."""
    result = []
    total = 0
    groups = {}
    for b in view.blocks:
        groups.setdefault(b.group, []).append(b)
    for index, c in enumerate(view.channels):
        if c.key.startswith("pdo:") or not (c.discrete or include_continuous):
            continue
        for blocks in groups.values():
            if blocks[-1].end < lo or blocks[0].start > hi:
                continue
            prev = math.nan
            pending = None
            n = 0
            last_end = None

            def flush():
                nonlocal total
                if pending:
                    total += 1
                    if len(result) < limit:
                        b, i, before, after = pending
                        result.append(Event(hit_at(b, i), c, before, after, n))

            for b in blocks:
                if last_end is None or b.start != last_end + b.step:
                    flush()
                    prev, pending, n = math.nan, None, 0
                for i, v in enumerate(b.values[index]):
                    if v == prev:
                        n += 1
                        continue
                    flush()
                    x = b.start + i * b.step
                    pending = (b, i, prev, v) if lo <= x <= hi and math.isfinite(prev) and math.isfinite(v) else None
                    prev, n = v, 1
                last_end = b.end
            flush()
    return sorted(result, key=lambda e: (e.hit.x, e.channel.key)), total


def number(v):
    return '' if not math.isfinite(v) else str(int(v)) if v.is_integer() else format(v, '.15g')


def write_csv(path: Path, view: View, lo: float, hi: float):
    """Export undecimated samples, exclusively create a new output file."""
    if Path(path).suffix.lower() != '.csv':
        raise ValueError('导出文件扩展名必须是 .csv。')
    count = 0
    # Exclusive create: never overwrite even if the save dialog confirmed.
    with Path(path).open('x', encoding='utf-8-sig', newline='') as stream:
        out = csv.writer(stream)
        out.writerow(('文件名', '物理行号', 'PLC本地秒时间', 'nMs(原始)', 'nSeq', '连续段',
                      ('相对末行毫秒' if view.scope.kind == 'snap' else '段内估算毫秒')
                      if view.period_ms is not None else '段内采样序数', '文件片段',
                      *(f'{c.label} ({c.field})' for c in view.channels)))
        for b in view.blocks:
            i, j = window(b, lo, hi)
            seg = b.plan.segment
            for r in range(i, j):
                seq = seg.seq_first + r
                x = (seq - (seg.seq_last if view.scope.kind == 'snap' else b.plan.origin)) * b.step
                out.writerow((b.plan.scan.path.name, seg.first + r, d.format_dt(b.seconds[r]), b.millis[r], seq,
                              b.group, x, b.plan.id, *(number(v[r]) for v in b.values)))
                count += 1
    return count


TOTAL_COLUMNS = (*SAMPLE_COLUMNS[:11], 'scan_period_ms', *SAMPLE_COLUMNS[11:])


def write_total_csv(path: Path, catalog: Catalog, segment_id: int | None = None,
                    progress: Callable[[str], None] = lambda _: None):
    """Write a decoded scan per row, independent of plotted channels and range."""
    path = Path(path)
    if path.suffix.lower() != '.csv':
        raise ValueError('导出文件扩展名必须是 .csv。')
    plans = [p for p in catalog.plans if p.segment.status == 'data'
             and (p.scan.kind == 'rec' if segment_id is None else p.id == segment_id)]
    if not plans:
        raise ValueError('所选范围没有可导出的样本。')
    period = catalog.period_ms
    count = 0
    # Open exclusively and only clean up a file that this operation created.
    stream = path.open('x', encoding='utf-8-sig', newline='')
    try:
        with stream:
            writer = csv.writer(stream)
            writer.writerow(TOTAL_COLUMNS)
            previous = None
            for i, p in enumerate(plans):
                progress(f'导出 {i+1}/{len(plans)}：{p.scan.path.name}')
                if p.scan != previous:
                    data = d.read_verified(p.scan)
                    previous = p.scan
                segment = p.segment
                for row in range(segment.first, segment.last + 1):
                    offset = (row - 1) * d.ROW_SIZE
                    sec, ms, seq = d.HEADER.unpack_from(data, offset)
                    body = d.decode_row(data, offset)
                    writer.writerow((p.scan.kind, p.continuous_id, p.id, p.scan.path.name, row, 'data',
                                     d.format_dt(sec), sec, ms, seq, '' if period is None else (seq - p.origin) * period,
                                     period or '', f'0x{body[-2]:08X}', f'0x{body[-1]:08X}', *body))
                    count += 1
    except BaseException:
        try:
            path.unlink()
        except OSError:
            pass
        raise
    return count
