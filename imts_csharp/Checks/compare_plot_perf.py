"""Same-machine old chart benchmark: 36 PDO channels, six groups, 1,000 × 650."""
from pathlib import Path
import statistics
import sys
import time
import tkinter as tk

root_dir = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(root_dir))
from log_csv_tool import viewer_model as m, viewer_chart as g

start = time.perf_counter()
catalog = m.catalog(Path(sys.argv[1]))
channels = m.PDO[:36]
view = m.build_view(catalog, m.Scope('rec'), channels)
loaded = time.perf_counter() - start
root = tk.Tk()
try:
    root.attributes('-alpha', 0.0)
    root.geometry('1000x650')
    plot = g.Trend(root, lambda _: None, lambda: None)
    plot.pack(fill='both', expand=True)
    plot.set_panels([(i, f'分图 {i + 1}', tuple((c.key, g.color(c, j)) for j, c in enumerate(channels[i*6:(i+1)*6]))) for i in range(6)], 6)
    plot.set_view(view)
    root.update()
    if not plot.canvas.winfo_viewable():
        root.wait_visibility(plot.canvas)
    root.update()
    lo, hi = plot.lo, plot.hi
    assert plot.canvas.winfo_width() >= 900 and plot.panel_capacity() == 6 and hi > lo, (plot.canvas.winfo_geometry(), lo, hi)
    times = []
    for i in range(12):
        start = time.perf_counter()
        plot.lo = lo + (hi - lo) * i / 30
        plot.hi = plot.lo + (hi - lo) * .22
        plot.draw()
        assert len(plot.plot_areas) == 6 and any(a[2] is not None for a in plot.plot_areas)
        root.update_idletasks()
        times.append((time.perf_counter() - start) * 1000)
    print(f'Tk {view.count:,} rows, 6 groups × 6 channels, scan/index {loaded:.2f}s, redraw median {statistics.median_high(times):.1f}ms, max {max(times):.1f}ms')
finally:
    root.destroy()


