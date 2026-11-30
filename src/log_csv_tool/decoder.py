"""Read-only decoder for the verified Line 4 ST_LogRow layout."""
from __future__ import annotations

import datetime as dt
import hashlib
import re
import struct
from collections import Counter
from dataclasses import dataclass
from pathlib import Path

ROW_SIZE = 1176
ROWS_PER_VOLUME = 7500
PERIOD_MS = 2
CLOCK_TOLERANCE_MS = 1100  # Whole-second quantization plus a small scan allowance.
_MAX_READ = (ROWS_PER_VOLUME + 1) * ROW_SIZE
LOG_NAME = re.compile(r"(rec|log)_\d+\.txt\Z", re.IGNORECASE)
HEADER = struct.Struct("<IIi")
MIN_PLC_SECONDS = 946684800  # 2000-01-01, excludes zero/garbage dates for this installation.
PLC_EPOCH = dt.datetime(1970, 1, 1)

# (offset relative to structure, struct code, IEC field name)
_MOVER = (
    (0, "h", "nMoverId"), (2, "h", "nCurDrvID"), (4, "h", "nLastDrvID"),
    (6, "h", "nNextDrvID"), (8, "I", "nRunState"), (12, "i", "nCuPos"),
    (16, "i", "nTarVelocity"), (20, "i", "nCuVelocity"), (24, "d", "fPrePos"),
)
_STATION = (
    (0, "B", "bMoverArrived"), (1, "B", "bDepartureEnable"), (2, "B", "bMoverExitSta"),
    (3, "B", "bProcessComplete"), (4, "B", "bSafeSignal"), (6, "h", "nStep"),
    (8, "h", "nCuMoverId"), (10, "h", "nTempCurMoverID"), (12, "h", "nStationID"),
    (14, "h", "nTargetStationID"), (16, "h", "nTempTargetStaID"),
)
_ENTER = (
    (0, "B", "bRequestEnter"), (1, "B", "bAllowEnter"), (2, "B", "bMoverEnterLine"),
    (4, "h", "nStep"), (6, "h", "nTempTarId"), (8, "h", "nFirstMoverId"),
    (10, "h", "nImportID"), (12, "h", "nTargetStationID"),
)
_EXIT = (
    (0, "B", "bRequestExit_raw_unreliable"), (1, "B", "bMoverExitLine"),
    (2, "B", "bAllowExit"), (4, "h", "nStep"), (6, "h", "nCuMoverId"),
    (8, "h", "nFirstMoverId"), (10, "h", "nExportID"), (12, "h", "nTargetStationID"),
)
_SYS = (
    (0, "h", "nAxisErrorID"), (2, "h", "nDriverErrorID"),
    (4, "I", "nDriveErrorCode"), (8, "I", "nSysErrorCode"),
)


def _layout():
    for line_id, base in ((0, 16), (3, 544)):
        prefix = f"line{line_id}_"
        yield base, "H", prefix + "count"
        for i in range(30):
            yield base + 4 + 4 * i, "i", f"{prefix}pdo{i:02d}"
        for i in range(8):
            for off, code, name in _MOVER:
                yield base + 128 + 32 * i + off, code, f"{prefix}mover{i}_{name}"
        for i in range(8):
            for off, code, name in _STATION:
                yield base + 384 + 18 * i + off, code, f"{prefix}station{i}_{name}"
    for label, base, fields in (("entry", 1072, _ENTER), ("exit", 1114, _EXIT)):
        for i in range(3):
            for off, code, name in fields:
                yield base + 14 * i + off, code, f"{label}{i}_{name}"
    for side, base in (("to_plc", 1156), ("from_plc", 1160)):
        for i in range(4):
            yield base + i, "B", f"comm_{side}{i}"
    for off, code, name in _SYS:
        yield 1164 + off, code, f"sys_{name}"


def _build_struct(fields):
    pos = 0
    codes = ["<"]
    for offset, code, _ in fields:
        if offset < pos:
            raise ValueError("Overlapping or unsorted schema fields")
        if offset > pos:
            codes.append(f"{offset - pos}x")
        codes.append(code)
        pos = offset + struct.calcsize("<" + code)
    result = struct.Struct("".join(codes))
    if result.size != ROW_SIZE:
        raise ValueError("Schema does not end at ST_LogRow boundary")
    return result


FIELDS = tuple(_layout())
FIELD_NAMES = tuple(name for _, _, name in FIELDS)
BODY = _build_struct(FIELDS)
MOVER_INDICES = tuple(i for i, f in enumerate(FIELD_NAMES) if f.endswith("_nMoverId"))
STATION_INDICES = tuple(i for i, f in enumerate(FIELD_NAMES) if f.endswith("_nStationID"))
_FIRST_IO_ID = 1082
_IO_IDS = struct.Struct('<h12xh12xh12xh12xh12xh')
# These exact slots contain non-binary bytes in verified controller logs.
# Preserve the raw values; the bytes do not establish a permission or request.
RAW_IO_FIELDS = frozenset(('entry2_bAllowEnter', 'exit2_bRequestExit_raw_unreliable', 'exit2_bAllowExit'))
_RAW_IO_OFFSETS = tuple((offset, name) for offset, _, name in FIELDS if name in RAW_IO_FIELDS)
_RAW_IO_OFFSET_SET = frozenset(offset for offset, _ in _RAW_IO_OFFSETS)
_BOOL_OFFSET = tuple(offset for offset in (
    tuple(base + 14 * i + j for base in (1072, 1114) for i in range(3) for j in range(3))
    + tuple(base + 384 + 18 * i + j for base in (16, 544) for i in range(8) for j in range(5))
) if offset not in _RAW_IO_OFFSET_SET)


# Treat the byte window as a little-endian integer and test its forbidden
# bits at once. Only strict BOOL slots contribute to this mask; even their
# least significant bits remain unrestricted. Padding and raw I/O are ignored.
_BOOL_START = min(_BOOL_OFFSET)
_BOOL_END = max(_BOOL_OFFSET) + 1
_BOOL_MASK = sum(0xfe << (8 * (p - _BOOL_START)) for p in _BOOL_OFFSET)


def clock_consistent(seconds: int, sequences: int, period_ms: int | None = PERIOD_MS) -> bool:
    return period_ms is None or abs(seconds * 1000 - sequences * period_ms) <= CLOCK_TOLERANCE_MS


def format_dt(seconds: int) -> str:
    # FC_LogTime converted RTC UTC to PLC-local seconds before serializing DT.
    return (PLC_EPOCH + dt.timedelta(seconds=seconds)).isoformat(sep=" ", timespec="seconds") if seconds else ""


def decode_row(data: bytes, offset: int = 0) -> tuple:
    return BODY.unpack_from(data, offset)


def _row_type(data, off, stamp, ms):
    if stamp == 0 and ms == 0 and not any(data[off + 16:off + ROW_SIZE]):
        return "placeholder"
    if stamp < MIN_PLC_SECONDS or ms > 999:
        return "invalid"
    # ID values describe configured objects, not the binary layout. Accept
    # non-negative IEC INTs, including zero and repeats across recorded slots.
    if min(_IO_IDS.unpack_from(data, off + _FIRST_IO_ID)) < 0:
        return "invalid"
    if int.from_bytes(data[off + _BOOL_START:off + _BOOL_END], 'little') & _BOOL_MASK:
        return "invalid"
    return "data"


def valid_row(data: bytes, offset: int = 0) -> bool:
    if offset < 0 or offset + ROW_SIZE > len(data):
        return False
    stamp, ms, _ = HEADER.unpack_from(data, offset)
    return _row_type(data, offset, stamp, ms) != "invalid"


@dataclass(frozen=True)
class Issue:
    code: str
    source_file: str
    first_row: int | str
    last_row: int | str
    detail: str


@dataclass(frozen=True)
class Segment:
    first: int  # 1-based, inclusive physical file row
    last: int
    dt_first: int
    dt_last: int
    seq_first: int
    seq_last: int
    status: str


@dataclass(frozen=True)
class Scan:
    path: Path
    kind: str
    sha256: bytes
    segments: tuple[Segment, ...]
    issues: tuple[Issue, ...]
    second_cycles: tuple[tuple[int, int], ...] = ()


class SourceChangedError(OSError):
    pass


def _read_volume(path: Path) -> bytes:
    with path.open("rb") as f:
        return f.read(_MAX_READ)


def scan_file(path: Path, period_ms: int | None = PERIOD_MS, *, verified: Scan | None = None) -> Scan:
    match = LOG_NAME.fullmatch(path.name)
    if match is None:
        raise ValueError(f"Unsupported log name: {path.name}")
    data = read_verified(verified) if verified is not None and verified.sha256 else _read_volume(path)
    n, trailing = divmod(len(data), ROW_SIZE)
    issues = []
    segments = []

    def issue(code, first, last, detail):
        issues.append(Issue(code, path.name, first, last, detail))

    if n < ROWS_PER_VOLUME:
        issue("SHORT_FILE", 1 if n else "", n if n else "", f"{n} complete rows; expected {ROWS_PER_VOLUME}")
    elif n > ROWS_PER_VOLUME:
        issue("EXCESS_ROWS", ROWS_PER_VOLUME + 1, "",
              f"File rejected: more than {ROWS_PER_VOLUME} complete rows (unsupported volume)")
        return Scan(path, match[1].lower(), b"", (), tuple(issues))
    if trailing:
        issue("TRAILING_BYTES", n + 1, n + 1, f"Ignored {trailing} bytes; incomplete {ROW_SIZE}-byte row")

    status = ""
    lo = prev_stamp = prev_seq = 0
    first_stamp = first_seq = 0
    boundary_seq = None
    second_cycles = Counter()
    non_binary = {}

    def finish(hi):
        if status == "invalid":
            issue("INVALID_ROWS", lo, hi, "Skipped: incompatible header, negative channel ID, or non-Boolean flag value")
        elif status:
            segments.append(Segment(lo, hi, first_stamp, prev_stamp, first_seq, prev_seq, status))
            if status == "placeholder":
                issue("PLACEHOLDER_ROWS", lo, hi, "Zero timestamp and payload; no real sample")

    for i in range(1, n + 1):
        off = (i - 1) * ROW_SIZE
        stamp, ms, seq = HEADER.unpack_from(data, off)
        current = _row_type(data, off, stamp, ms)
        if current == "data":
            for pos, name in _RAW_IO_OFFSETS:
                value = data[off + pos]
                if value > 1:
                    first, _, count, seen = non_binary.get(name, (i, i, 0, None))
                    if seen is None:
                        seen = set()
                    seen.add(value)
                    non_binary[name] = (first, i, count + 1, seen)
        adjacent = seq == prev_seq + 1 and 0 <= stamp - prev_stamp <= 1
        if period_ms is None:
            if current != "data" or status != "data" or not adjacent:
                boundary_seq = None
            elif stamp == prev_stamp + 1:
                if boundary_seq is not None:
                    second_cycles[seq - boundary_seq] += 1
                boundary_seq = seq
        jump = current == status and current != "invalid" and (
            not adjacent or not clock_consistent(stamp - first_stamp, seq - first_seq, period_ms)
        )
        if current != status or jump:
            finish(i - 1)
            if jump:
                issue("FILE_DISCONTINUITY", i - 1, i,
                      f"seq {prev_seq} -> {seq}; clock delta {stamp - prev_stamp}s; "
                      f"from segment start: {seq - first_seq} seq / {stamp - first_stamp}s")
            lo, first_stamp, first_seq, status = i, stamp, seq, current
        prev_stamp, prev_seq = stamp, seq
    finish(n)
    for _, name in _RAW_IO_OFFSETS:
        if name in non_binary:
            first, last, count, seen = non_binary[name]
            values = ", ".join(str(value) for value in sorted(seen))
            issue("NON_BINARY_IO_VALUE", first, last,
                  f"{name}: {count} non-binary samples; raw values: {values}; rows retained")
    return Scan(path, match[1].lower(), hashlib.sha256(data).digest(), tuple(segments), tuple(issues),
                tuple(second_cycles.items()))


def read_verified(scan: Scan) -> bytes:
    data = _read_volume(scan.path)
    if hashlib.sha256(data).digest() != scan.sha256:
        raise SourceChangedError(f"Input changed after scanning: {scan.path}")
    return data
