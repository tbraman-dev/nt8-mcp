"""Order book per time step from NinjaTrader market-replay .nrd files: real resting size per price, no NinjaTrader.

The base for a liquidity heatmap, pull / stack studies or a depth replay in Python. Built on nrd_offline's L2 decode.

    book(replay_dir, contract, session_date, step=1, t_from="", t_to="") -> dict
        t      int64 [n]        ns UTC, end of each step (the book as it stood at that moment)
        price  float [n, 2, L]  side 0 = ask, 1 = bid; level 0 = best; 0 = empty level
        lots   int32 [n, 2, L]
        tick, contract, session, step, fmt ("level": removes carry price 0, "position": removes carry a price)
    grid(d, j0, j1)  -> (base_tick, ask_lots[n, rows], bid_lots[n, rows]); row r price = (base_tick + r) * tick
    shade(lots)      -> uint8 0..255 rank shade per cell (base tone for empty cells)
    save(d, path) / load(path): compressed .npz cache

Session date D = 18:00 New York time on D-1 to 17:00 on D (CME Globex day). .nrd files are UTC days, so a session
reads two files. The book is NinjaTrader's position ladder for both feed formats: add inserts at a position, remove
deletes at a position, update sets one. A book keyed by level number does NOT fit the replay files: on a real ES
day it matched the file's own best bid / ask on 88% of seconds, the position ladder on 98%.
"""
from __future__ import annotations

import datetime as dt
from pathlib import Path
from zoneinfo import ZoneInfo

import numpy as np

from nt8_mcp import nrd_offline

NY, UTC = ZoneInfo("America/New_York"), dt.timezone.utc


def _ns(d: dt.datetime) -> int:
    return int(d.astimezone(UTC).timestamp()) * 1_000_000_000


def _load(replay_dir, contract, days):
    parts, tick = [], None
    for day in days:
        f = Path(replay_dir) / contract / (day.strftime("%Y%m%d") + ".nrd")
        if not f.exists():
            continue
        raw = f.read_bytes()
        slots = nrd_offline.parse_headers(raw[:nrd_offline.N_SLOTS * 80])
        tick = tick or next((s["tick"] for s in slots if s["count"]), None)
        parts.append(nrd_offline.decode(raw[nrd_offline.N_SLOTS * 80:], slots, want_l1=False, want_l2=True)["L2"])
    if not parts:
        raise FileNotFoundError(f"no .nrd for {contract} on {[d.isoformat() for d in days]}")
    return [np.concatenate([p[i] for p in parts]) for i in range(6)], tick


def ladder(ts, side, op, pos, price, vol, edges, levels):
    """One pass of the position ladder; column j = the book at edges[j] (events with ts < edges[j])."""
    n = len(edges)
    P = np.zeros((n, 2, levels)); V = np.zeros((n, 2, levels), np.int32)
    books = ([], [])

    def snap(j):
        for s in (0, 1):
            for k, (p, v) in enumerate(books[s][:levels]):
                P[j, s, k] = p; V[j, s, k] = v

    j = 0
    if n == 0:
        return P, V
    e = edges[0]
    for t, s, o, k, p, v in zip(ts.tolist(), side.tolist(), op.tolist(), pos.tolist(), price.tolist(), vol.tolist()):
        while t >= e:
            snap(j); j += 1
            if j == n:
                return P, V
            e = edges[j]
        b = books[s]
        if o == 0:
            b.insert(k, (p, v))
        elif o == 1:
            if k < len(b): b[k] = (p, v)
        elif k < len(b):
            b.pop(k)
    for jj in range(j, n):
        snap(jj)
    return P, V


def book(replay_dir, contract: str, session_date: str, step: int = 1, t_from: str = "", t_to: str = "") -> dict:
    D = dt.date.fromisoformat(str(session_date))
    prev = D - dt.timedelta(days=1)
    t0 = dt.datetime.combine(prev, dt.time(18), NY)
    t1 = dt.datetime.combine(D, dt.time(17), NY)
    if t_from:
        t0 = dt.datetime.combine(D if t_from < "18:00" else prev, dt.time.fromisoformat(t_from), NY)
    if t_to:
        t1 = dt.datetime.combine(D if t_to <= "18:00" else prev, dt.time.fromisoformat(t_to), NY)
    if t1 <= t0 or step < 1:
        raise ValueError("need t_from < t_to and step >= 1")
    u0, u1 = t0.astimezone(UTC).date(), t1.astimezone(UTC).date()
    days = [u0 + dt.timedelta(days=i) for i in range((u1 - u0).days + 1)]
    (ts, side, op, pos, price, vol), tick = _load(replay_dir, contract, days)
    edges = np.arange(_ns(t0) + step * 10**9, _ns(t1) + 1, step * 10**9, dtype=np.int64)
    rm = op == 2
    fmt = "level" if rm.any() and bool((price[rm] == 0).all()) else "position"
    P, V = ladder(ts, side, op, pos, price, vol, edges, int(pos.max()) + 1 if len(pos) else 1)
    return dict(contract=contract, session=str(D), step=step, tick=tick, fmt=fmt, t=edges, price=P, lots=V)


def grid(d: dict, j0: int = 0, j1: int | None = None):
    """Dense lots by price for columns j0..j1: (base_tick, ask_lots[n, rows], bid_lots[n, rows])."""
    P, V, tick = d["price"][j0:j1], d["lots"][j0:j1], d["tick"]
    live = V > 0
    if not live.any():
        z = np.zeros((len(P), 0), np.int32)
        return 0, z, z
    tk = np.rint(P / tick).astype(np.int64)
    lo, hi = int(tk[live].min()), int(tk[live].max())
    out = np.zeros((2, len(P), hi - lo + 1), np.int32)
    c, s, k = np.nonzero(live)
    np.add.at(out, (s, c, tk[c, s, k] - lo), V[c, s, k])
    return lo, out[0], out[1]


def shade(lots, base: int = 44):
    """0..255 shade per cell: rank of the cell among the window's non-empty cells; empty cells get `base`."""
    lots = np.asarray(lots)
    nz = np.sort(lots[lots > 0])
    if nz.size == 0:
        return np.full(lots.shape, base, np.uint8)
    q = np.searchsorted(nz, lots, side="right") / nz.size
    return np.where(lots > 0, base + 1 + q * (254 - base), base).astype(np.uint8)


def ny_times(d: dict) -> list:
    return [dt.datetime.fromtimestamp(x / 1e9, UTC).astimezone(NY) for x in d["t"]]


def save(d: dict, path) -> Path:
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    np.savez_compressed(path, price=d["price"].astype(np.float32), lots=d["lots"], t=d["t"],
                        meta=np.array([d["contract"], d["session"], str(d["step"]), repr(d["tick"]), d["fmt"]]))
    return path


def load(path) -> dict:
    z = np.load(path)
    c, s, st, tk, fmt = z["meta"].tolist()
    return dict(contract=c, session=s, step=int(st), tick=float(tk), fmt=fmt, t=z["t"],
                price=z["price"].astype(float), lots=z["lots"])
