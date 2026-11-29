"""Compare full C# CSV output with the Python V2 writer on pinned real fixtures."""
import csv
import math
import subprocess
import sys
import tempfile
from pathlib import Path

root = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(root))
from log_csv_tool import viewer_model as model


def compare(sdk, dll, temp, path, choose_piece):
    cat = model.catalog(path)
    valid = [p for p in cat.plans if p.segment.status == 'data']
    selected = choose_piece(valid)
    args = [] if selected is None else [str(selected.id)]
    left, right = temp / 'python.csv', temp / 'csharp.csv'
    expected = model.write_total_csv(left, cat, None if selected is None else selected.id)
    subprocess.run([sdk, dll, '--total', str(path), str(right), *args], check=True)
    with left.open(encoding='utf-8-sig', newline='') as a, right.open(encoding='utf-8-sig', newline='') as b:
        aa, bb = csv.reader(a), csv.reader(b)
        x, y = next(aa), next(bb)
        assert x == y and len(x) == 456, (len(x), len(y))
        seen = 0
        for i, (x, y) in enumerate(zip(aa, bb, strict=True), 2):
            assert len(x) == len(y) == 456
            assert x[:14] == y[:14], (path, i, x[:14], y[:14])
            for j, (av, bv) in enumerate(zip(x[14:], y[14:], strict=True), 15):
                if av != bv:
                    f, g = float(av), float(bv)
                    assert f == g or (math.isnan(f) and math.isnan(g)), (path, i, j, av, bv)
            seen += 1
        assert seen == expected, (seen, expected)
    with right.open('rb') as fp:
        assert fp.read(3) == b'\xef\xbb\xbf'
    left.unlink()
    right.unlink()
    print(f'PASS: {path.name}, {cat.period_ms=}, {expected:,} rows × 456 columns', flush=True)


if __name__ == '__main__':
    sdk, dll = sys.argv[1:]
    modern = sorted(p for p in (root / 'Logs').iterdir() if p.is_dir())[0]
    old = root / 'logs_old' / 'rypd2_11260120'
    raw_io = root / 'logs_old' / 'rkdgh_11260034'
    sample = sorted(modern.glob('rec_*.txt'))[0]
    with tempfile.TemporaryDirectory(prefix='imts-csv-parity-') as scratch:
        temp = Path(scratch)
        compare(sdk, dll, temp, modern, lambda plans: next(p for p in plans if p.scan.kind == 'rec'))
        compare(sdk, dll, temp, old / 'log_4.txt', lambda plans: plans[-1])
        io_issue = next(i for i in model.catalog(raw_io).issues if i.code == 'NON_BINARY_IO_VALUE')
        compare(sdk, dll, temp, raw_io, lambda plans: next(p for p in plans if p.scan.path.name == io_issue.source_file))
        # Two adjacent real rows intentionally lack a full-clock window for period inference.
        short = temp / sample.name
        with sample.open('rb') as fp:
            short.write_bytes(fp.read(1176 * 2))
        assert model.catalog(short).period_ms is None
        # A mixed directory checks that all included recs are emitted, but no snapshot leaks in.
        (temp / 'rec_98765.txt').write_bytes(short.read_bytes())
        (temp / 'log_98765.txt').write_bytes(short.read_bytes())
        compare(sdk, dll, temp, temp, lambda plans: None)
        compare(sdk, dll, temp, sample, lambda plans: None)

