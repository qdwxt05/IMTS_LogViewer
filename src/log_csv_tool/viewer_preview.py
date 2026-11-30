"""Multiresolution extrema for plot-only sampling, separate from raw data."""
from array import array
import math

BASE = 32
EMPTY, MIXED = -1, -2


def display_runs(values, left: int, right: int, width: int):
    """Preserve first/last and range extrema per bin, split at every NaN."""
    stride = max(1, math.ceil((right - left) / max(1, width // 2)))
    runs, run = [], []
    i = left
    while i < right:
        if not math.isfinite(values[i]):
            if run:
                runs.append(run)
                run = []
            i += 1
            continue
        j = i + 1
        low = high = i
        stop = min(i + stride, right)
        while j < stop:
            v = values[j]
            if not math.isfinite(v):
                break
            if v < values[low]:
                low = j
            if v > values[high]:
                high = j
            j += 1
        run.extend((k, values[k]) for k in sorted({i, low, high, j - 1}))
        i = j
    if run:
        runs.append(run)
    return runs


class Index:
    """Compact extrema per aligned bucket, built in the log-reading worker.

    Leaves cover BASE samples. Parents merge their children unless either
    contains a gap. Missing buckets are skipped; mixed buckets are descended.
    """
    __slots__ = ('length', 'levels', 'nbytes')

    def __init__(self, values, *, dense=False):
        self.length = len(values)
        # Blocks are bounded by the 7,500-row volume. Use signed extrema offsets
        # to also encode entirely missing and mixed buckets.
        leaf = array('h')
        for start in range(0, len(values), BASE):
            chunk = values[start:start + BASE]
            if dense or all(map(math.isfinite, chunk)):
                leaf.extend((start + chunk.index(min(chunk)), start + chunk.index(max(chunk))))
            else:
                status = MIXED if any(map(math.isfinite, chunk)) else EMPTY
                leaf.extend((status, status))
        self.levels = [leaf]
        child = leaf
        while len(child) > 2:
            parent = array('h')
            for i in range(0, len(child), 4):
                low, high = child[i], child[i + 1]
                if i + 2 < len(child):
                    nlow, nhigh = child[i + 2], child[i + 3]
                    if low >= 0 and nlow >= 0:
                        low = nlow if values[nlow] < values[low] else low
                        high = nhigh if values[nhigh] > values[high] else high
                    elif low != EMPTY or nlow != EMPTY:
                        low = high = MIXED
                parent.extend((low, high))
            self.levels.append(parent)
            child = parent
        self.nbytes = sum(len(level) * level.itemsize for level in self.levels)

    def runs(self, values, left, right, width):
        stride = math.ceil((right - left) / max(1, width // 2))
        if stride < BASE:
            return display_runs(values, left, right, width)
        level = min(len(self.levels) - 1, ((stride - 1) // BASE).bit_length())
        runs = []

        def append(points):
            if runs and runs[-1][-1][0] + 1 == points[0][0]:
                runs[-1].extend(points)
            else:
                runs.append(points)

        def collect(at, start):
            step = BASE << at
            end = min(start + step, self.length)
            a, z = max(left, start), min(right, end)
            if a >= z:
                return
            layer = self.levels[at]
            i = 2 * (start // step)
            low = layer[i]
            if low == EMPTY:
                return
            if low >= 0 and a == start and z == end:
                high = layer[i + 1]
                append([(j, values[j]) for j in sorted({start, low, high, end - 1})])
            elif at:
                collect(at - 1, start)
                collect(at - 1, start + step // 2)
            else:
                for run in display_runs(values, a, z, 2):
                    append(run)

        step = BASE << level
        for start in range(left // step * step, right, step):
            collect(level, start)
        return runs
