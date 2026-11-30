"""Export Line 4 binary volumes and an audit trail as UTF-8 BOM CSV."""
from __future__ import annotations

import argparse
import csv
import datetime as dt
import sys
from dataclasses import dataclass
from pathlib import Path

if __package__:
    from . import decoder as d
else:
    import decoder as d

ROOT = Path(__file__).resolve().parent.parent
SAMPLE_COLUMNS = (
    "kind", "continuous_id", "segment_id", "source_file", "source_row", "row_status",
    "plc_local_time", "plc_seconds_raw", "ms_raw", "seq", "elapsed_est_ms",
    "sys_drive_error_hex", "sys_error_hex",
) + d.FIELD_NAMES
SEGMENT_COLUMNS = (
    "segment_id", "continuous_id", "kind", "source_file", "row_status",
    "first_row", "last_row", "row_count", "first_plc_time", "last_plc_time",
    "seq_first", "seq_last", "first_elapsed_est_ms", "last_elapsed_est_ms", "exported_rows",
)
ISSUE_COLUMNS = ("code", "source_file", "first_row", "last_row", "detail")
_EMPTY_BODY = ("",) * len(d.FIELD_NAMES)


@dataclass(frozen=True)
class Planned:
    id: int
    continuous_id: str
    origin: int
    origin_dt: int
    scan: d.Scan
    segment: d.Segment


def plan_segments(scans: list[d.Scan], period_ms: int | None = d.PERIOD_MS) -> tuple[list[Planned], list[d.Issue]]:
    issues = [issue for scan in scans for issue in scan.issues]
    items = []
    physical_barriers = set()
    for scan in scans:
        last = 0
        for seg in scan.segments:
            items.append((scan, seg))
            if seg.first != last + 1:
                physical_barriers.add((scan.path, seg.first))  # Skipped incompatible rows.
            last = seg.last
    # Snapshot files and untimed rows never participate in stream continuity.
    items.sort(key=lambda item: (
        item[1].status == "placeholder", item[1].dt_first, item[1].seq_first,
        item[0].path.name.lower(), item[1].first,
    ))
    planned = []
    furthest_rec: Planned | None = None
    endpoints: dict[int, list[Planned]] = {}
    record_group = snapshot_group = placeholder_group = 0
    for scan, seg in items:
        start, start_dt = seg.seq_first, seg.dt_first
        if seg.status == "placeholder":
            placeholder_group += 1
            group = f"P{placeholder_group:04d}"
        elif scan.kind == "log":
            snapshot_group += 1
            group = f"S{snapshot_group:04d}"
        else:
            barrier = (scan.path, seg.first) in physical_barriers
            candidates = [p for p in endpoints.get(seg.seq_first - 1, ()) if (
                not barrier and 0 <= seg.dt_first - p.segment.dt_last <= 1
                and d.clock_consistent(seg.dt_last - p.origin_dt, seg.seq_last - p.origin, period_ms)
            )]
            if len(candidates) == 1:
                p = candidates[0]
                endpoints[p.segment.seq_last].remove(p)
                if not endpoints[p.segment.seq_last]:
                    del endpoints[p.segment.seq_last]
                group, start, start_dt = p.continuous_id, p.origin, p.origin_dt
            else:
                record_group += 1
                group = f"R{record_group:04d}"
                if furthest_rec is not None:
                    prev = furthest_rec.segment
                    diff = seg.seq_first - prev.seq_last
                    seconds = seg.dt_first - prev.dt_last
                    if barrier:
                        code = "STREAM_REJECTED_ROWS_BREAK"
                    elif len(candidates) > 1:
                        code = "STREAM_AMBIGUOUS_PREDECESSOR"
                    elif diff <= 0:
                        code = "STREAM_RESET_OR_OVERLAP"
                    elif diff > 1:
                        code = "STREAM_GAP"
                    else:
                        code = "STREAM_CLOCK_BREAK"
                    detail = (
                        f"Previous {furthest_rec.scan.path.name}:{prev.last} seq {prev.seq_last}; "
                        f"current seq {seg.seq_first}; clock delta {seconds}s"
                    )
                    if code == "STREAM_GAP":
                        detail += f"; {diff - 1} sequence values absent between supplied segments"
                    issues.append(d.Issue(code, scan.path.name, seg.first, seg.first, detail))
        item = Planned(len(planned) + 1, group, start, start_dt, scan, seg)
        planned.append(item)
        if scan.kind == "rec" and seg.status == "data":
            endpoints.setdefault(seg.seq_last, []).append(item)
            if furthest_rec is None or (seg.dt_last, seg.seq_last) >= (
                furthest_rec.segment.dt_last, furthest_rec.segment.seq_last
            ):
                furthest_rec = item
    return planned, issues


def all_inputs(path: Path) -> list[Path]:
    if path.is_file():
        if not d.LOG_NAME.fullmatch(path.name):
            raise ValueError("Input must be named rec_<number>.txt or log_<number>.txt")
        return [path]
    if path.is_dir():
        return sorted((p for p in path.iterdir() if p.is_file() and d.LOG_NAME.fullmatch(p.name)),
                      key=lambda p: p.name.lower())
    raise ValueError(f"Input does not exist: {path}")


def parse_timestamp(value: str) -> int:
    try:
        t = dt.datetime.fromisoformat(value)
    except ValueError as ex:
        raise argparse.ArgumentTypeError("Use local ISO time: YYYY-MM-DDTHH:MM:SS") from ex
    if t.tzinfo is not None or t.microsecond:
        raise argparse.ArgumentTypeError("Use PLC local time in full seconds, without offset or timezone")
    return int((t - d.PLC_EPOCH).total_seconds())


def positive_mover(value: str) -> int:
    n = int(value)
    if not 1 <= n <= 32767:
        raise argparse.ArgumentTypeError("Mover ID must be 1..32767")
    return n


def station_id(value: str) -> int:
    n = int(value)
    if not 0 <= n <= 32767:
        raise argparse.ArgumentTypeError("Station ID must be 0..32767")
    return n


def open_csv(path: Path):
    return path.open("x", encoding="utf-8-sig", newline="")


def export(out: Path, plans: list[Planned], issues: list[d.Issue], args: argparse.Namespace) -> int:
    count = 0
    seen_path = None
    data = b""
    body_filter = args.mover is not None or args.station is not None
    time_filter = args.start is not None or args.end is not None
    fmt_cache = {}

    def stamp_text(sec):
        if sec not in fmt_cache:
            # Log ranges are usually small. Bound even if a malformed file
            # supplies a different plausible date in every physical row.
            if len(fmt_cache) >= 4096:
                fmt_cache.clear()
            fmt_cache[sec] = d.format_dt(sec)
        return fmt_cache[sec]

    with open_csv(out / "samples.csv") as sf, open_csv(out / "segments.csv") as gf, open_csv(out / "issues.csv") as ef:
        samples, segments, issue_rows = (csv.writer(f) for f in (sf, gf, ef))
        samples.writerow(SAMPLE_COLUMNS)
        segments.writerow(SEGMENT_COLUMNS)
        issue_rows.writerow(ISSUE_COLUMNS)
        for i in issues:
            issue_rows.writerow((i.code, i.source_file, i.first_row, i.last_row, i.detail))
        for p in plans:
            scan, seg = p.scan, p.segment
            if scan.path != seen_path:
                data = d.read_verified(scan)
                seen_path = scan.path
            prefix = (scan.kind, p.continuous_id, p.id, scan.path.name)
            placeholder = seg.status == "placeholder"
            selected = 0
            for n in range(seg.first, seg.last + 1):
                offset = (n - 1) * d.ROW_SIZE
                stamp, ms, seq = d.HEADER.unpack_from(data, offset)
                if placeholder:
                    if body_filter or time_filter:
                        continue
                    elapsed = drive_hex = sys_hex = ""
                    body = _EMPTY_BODY
                else:
                    if (args.start is not None and stamp < args.start) or (args.end is not None and stamp >= args.end):
                        continue
                    body = d.decode_row(data, offset)
                    if args.mover is not None and not any(body[i] == args.mover for i in d.MOVER_INDICES):
                        continue
                    if args.station is not None and not any(body[i] == args.station for i in d.STATION_INDICES):
                        continue
                    elapsed = (seq - p.origin) * d.PERIOD_MS
                    drive_hex, sys_hex = (f"0x{v:08X}" for v in body[-2:])
                samples.writerow(prefix + (n, seg.status, stamp_text(stamp), stamp, ms, seq,
                                           elapsed, drive_hex, sys_hex) + body)
                selected += 1
            segments.writerow((p.id, p.continuous_id, scan.kind, scan.path.name, seg.status, seg.first,
                               seg.last, seg.last - seg.first + 1, stamp_text(seg.dt_first), stamp_text(seg.dt_last),
                               seg.seq_first, seg.seq_last,
                               "" if placeholder else (seg.seq_first - p.origin) * d.PERIOD_MS,
                               "" if placeholder else (seg.seq_last - p.origin) * d.PERIOD_MS, selected))
            count += selected
    return count


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Batch decode Line 4 1176-byte binary logs to UTF-8 CSV. Offline only.")
    parser.add_argument("input", metavar="INPUT", nargs="?", type=Path, default=ROOT / "log",
                        help="log folder or a rec_<n>.txt / log_<n>.txt file (default: project log folder)")
    parser.add_argument("--out", type=Path, metavar="NEW_FOLDER", help="new export folder; existing paths are never overwritten")
    parser.add_argument("--start", type=parse_timestamp, metavar="YYYY-MM-DDTHH:MM:SS", help="inclusive PLC local timestamp")
    parser.add_argument("--end", type=parse_timestamp, metavar="YYYY-MM-DDTHH:MM:SS", help="exclusive PLC local timestamp")
    parser.add_argument("--mover", type=positive_mover, metavar="ID", help="require a recorded mover ID in line 0 or 3")
    parser.add_argument("--station", type=station_id, metavar="ID", help="require a recorded station ID in line 0 or 3")
    args = parser.parse_args(argv)
    if args.start is not None and args.end is not None and args.start >= args.end:
        parser.error("--start must be earlier than --end")
    out = args.out or ROOT / "csv_exports" / dt.datetime.now().strftime("run_%Y%m%d_%H%M%S_%f")
    created = False
    try:
        paths = all_inputs(args.input)
        if not paths:
            raise ValueError("No rec_<n>.txt or log_<n>.txt found in input folder")
        scans = [d.scan_file(p) for p in paths]
        planned, issues = plan_segments(scans)
        out.mkdir(parents=True, exist_ok=False)
        created = True
        marker = out / ".incomplete"
        marker.write_text("Export not finished. Ignore partial CSVs.\n", encoding="utf-8")
        count = export(out, planned, issues, args)
        marker.unlink()
        print(f"CSV: {out.resolve()}")
        print(f"Files: {len(scans)} | segments: {len(planned)} | exported rows: {count} | issues: {len(issues)}")
        if not any(p.segment.status == "data" for p in planned):
            print("No compatible data rows; see issues.csv.", file=sys.stderr)
            return 2
        return 0
    except KeyboardInterrupt:
        print("Export cancelled." + (f" Incomplete output: {out}" if created else ""), file=sys.stderr)
        return 130
    except (ValueError, OSError, csv.Error) as ex:
        print(f"Export failed: {ex}" + (f" Incomplete output: {out}" if created else ""), file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
