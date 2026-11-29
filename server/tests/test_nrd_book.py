"""nt8_mcp.nrd_book: the position ladder, the price grid, the shade and the npz cache, on hand-made events."""

import os
import sys
import tempfile

_HERE = os.path.dirname(os.path.abspath(__file__))
sys.path[:0] = [_HERE, os.path.join(_HERE, "..")]

try:
    import numpy as np
    from nt8_mcp import nrd_book as B
except ImportError as _e:       # numpy / pyarrow are not declared dependencies of nt8-mcp
    B = None
    _WHY = str(_e)

S = 1_000_000_000  # one second in ns


def _skip() -> bool:
    if B is None:
        print(f"      (nrd_book unavailable: {_WHY}) — skipped")
        return True
    return False


def _events(rows):
    # rows: (t_s, side, op, pos, price, vol); op 0 add, 1 update, 2 remove
    a = np.array(rows, dtype=float)
    return (a[:, 0].astype(np.int64) * S, a[:, 1].astype(np.int8), a[:, 2].astype(np.int8),
            a[:, 3].astype(np.int32), a[:, 4], a[:, 5].astype(np.int64))


def test_ladder_inserts_deletes_and_updates_by_position():
    if _skip():
        return
    ev = _events([
        (0, 0, 0, 0, 100.25, 5), (0, 0, 0, 1, 100.50, 7),    # ask 100.25 x5, 100.50 x7
        (0, 1, 0, 0, 100.00, 3),                              # bid 100.00 x3
        (1, 1, 0, 0, 100.25, 9),                              # new best bid inserted at 0: old best moves to level 1
        (1, 0, 2, 0, 0.0, 0),                                 # ask level 0 removed (price 0, the newer feed): 100.50 is best
        (2, 0, 1, 0, 100.50, 2),                              # update the best ask size
    ])
    P, V = B.ladder(*ev, edges=np.array([1, 2, 3]) * S, levels=2)
    assert P[0, 0].tolist() == [100.25, 100.50] and V[0, 0].tolist() == [5, 7]
    assert P[0, 1].tolist() == [100.00, 0.0] and V[0, 1].tolist() == [3, 0]
    assert P[1, 1].tolist() == [100.25, 100.00] and V[1, 1].tolist() == [9, 3]
    assert P[1, 0].tolist() == [100.50, 0.0] and V[1, 0].tolist() == [7, 0]
    assert V[2, 0].tolist() == [2, 0]


def test_grid_and_shade():
    if _skip():
        return
    d = dict(tick=0.25, price=np.array([[[100.5, 0.0], [100.0, 99.75]]]), lots=np.array([[[4, 0], [6, 2]]], np.int32))
    base, ask, bid = B.grid(d)
    assert base * 0.25 == 99.75
    assert ask.tolist() == [[0, 0, 0, 4]] and bid.tolist() == [[2, 6, 0, 0]]
    sh = B.shade(ask + bid)
    assert sh[0, 2] == 44 and sh[0, 1] == 255 and 44 < sh[0, 0] < sh[0, 3] < 255


def test_save_load_round_trip():
    if _skip():
        return
    d = dict(contract="ES 12-26", session="2026-01-02", step=1, tick=0.25, fmt="level",
             t=np.array([S, 2 * S]), price=np.array([[[100.25], [100.0]]] * 2), lots=np.ones((2, 2, 1), np.int32))
    with tempfile.TemporaryDirectory() as tmp:
        e = B.load(B.save(d, os.path.join(tmp, "x.npz")))
    assert e["contract"] == "ES 12-26" and e["tick"] == 0.25 and e["fmt"] == "level"
    assert e["price"].tolist() == d["price"].tolist() and e["t"].tolist() == d["t"].tolist()


def test_book_without_files_raises():
    if _skip():
        return
    with tempfile.TemporaryDirectory() as tmp:
        try:
            B.book(tmp, "ES 12-26", "2026-01-02")
        except FileNotFoundError:
            return
    raise AssertionError("book() must raise FileNotFoundError when no .nrd exists")
