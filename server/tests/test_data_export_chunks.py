"""Behavioural pins for the export chunk plan in addon/NT8Bridge.DataExport.cs.

The C# methods are pure DateTime logic, so this test extracts their exact source, compiles it with
the framework compiler into a scratch probe, and runs the probe. It never starts NinjaTrader and it
never touches the live AddOn. The minute regression is behavioural: minute:2 through minute:1440
must query one calendar day beyond the inclusive end while still filtering output at that end.
"""

import os
import shutil
import subprocess
import tempfile

_HERE = os.path.dirname(os.path.abspath(__file__))
_REPO = os.path.abspath(os.path.join(_HERE, "..", ".."))
_SOURCE = os.path.join(_REPO, "addon", "NT8Bridge.DataExport.cs")


def _read_source() -> str:
    with open(_SOURCE, encoding="utf-8") as fh:
        return fh.read()


def _extract_method(source: str, signature: str) -> str:
    """Extract one method by signature, balancing braces outside strings and comments."""
    start = source.index(signature)
    brace = source.index("{", start)
    depth = 0
    in_string = in_char = in_line = in_block = escaped = False
    i = brace
    while i < len(source):
        ch = source[i]
        nxt = source[i + 1] if i + 1 < len(source) else ""
        if in_line:
            if ch in "\r\n":
                in_line = False
        elif in_block:
            if ch == "*" and nxt == "/":
                in_block = False
                i += 1
        elif in_string:
            if escaped:
                escaped = False
            elif ch == "\\":
                escaped = True
            elif ch == '"':
                in_string = False
        elif in_char:
            if escaped:
                escaped = False
            elif ch == "\\":
                escaped = True
            elif ch == "'":
                in_char = False
        elif ch == "/" and nxt == "/":
            in_line = True
            i += 1
        elif ch == "/" and nxt == "*":
            in_block = True
            i += 1
        elif ch == '"':
            in_string = True
        elif ch == "'":
            in_char = True
        elif ch == "{":
            depth += 1
        elif ch == "}":
            depth -= 1
            if depth == 0:
                return source[start:i + 1]
        i += 1
    raise AssertionError(f"unbalanced method body for {signature}")


def _csc() -> str | None:
    candidates = [
        shutil.which("csc"),
        r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
        r"C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe",
    ]
    for candidate in candidates:
        if candidate and os.path.isfile(candidate):
            return candidate
    return None


def _compile_probe():
    compiler = _csc()
    if compiler is None:
        print("      skip: framework csc.exe not found")
        return None

    source = _read_source()
    chunks = _extract_method(
        source,
        "private static List<Tuple<DateTime, DateTime, DateTime>> Data_ExportChunks",
    )
    try:
        current = _extract_method(
            source,
            "private static string Data_ExportCurrentDate",
        )
    except ValueError:
        # The chunk regression must still execute behaviourally on a head that predates the
        # display-date helper. The separate current-date test pins that helper's production use.
        current = """private static string Data_ExportCurrentDate(Data_ExportJob job, DateTime chunkStart)
{
    DateTime shown = chunkStart.Date > job.To.Date ? job.To.Date : chunkStart.Date;
    return shown.ToString(\"yyyyMMdd\", CultureInfo.InvariantCulture);
}"""

    harness = """using System;
using System.Collections.Generic;
using System.Globalization;

public static class ExportChunkProbe
{
    private sealed class Data_ExportJob
    {
        public string Kind = "minute";
        public int Value = 1;
        public DateTime From, To;
    }

%s

%s

    public static int Main(string[] args)
    {
        string[] parts = args[0].Split(':');
        var job = new Data_ExportJob
        {
            Kind = parts[0],
            Value = int.Parse(parts[1], CultureInfo.InvariantCulture),
            From = DateTime.ParseExact(args[1], "yyyyMMdd", CultureInfo.InvariantCulture),
            To = DateTime.ParseExact(args[2], "yyyyMMdd", CultureInfo.InvariantCulture)
        };
        DateTime endExclusive = job.To.Date.AddDays(1);
        foreach (var chunk in Data_ExportChunks(job, endExclusive))
        {
            Console.WriteLine("chunk|" + chunk.Item1.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                + "|" + chunk.Item2.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                + "|" + chunk.Item3.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        }
        Console.WriteLine("current|" + Data_ExportCurrentDate(job, endExclusive));
        return 0;
    }
}
""" % (chunks, current)

    scratch = tempfile.mkdtemp(prefix="nt8-export-chunks-")
    cs = os.path.join(scratch, "ExportChunkProbe.cs")
    exe = os.path.join(scratch, "ExportChunkProbe.exe")
    with open(cs, "w", encoding="utf-8") as fh:
        fh.write(harness)
    build = subprocess.run([compiler, "/nologo", "/out:" + exe, cs],
                           capture_output=True, text=True, timeout=30)
    if build.returncode != 0:
        shutil.rmtree(scratch, ignore_errors=True)
        raise AssertionError("probe compile failed:\n" + build.stdout + build.stderr)
    return scratch, exe


def _run_probe(probe, interval: str, from_date: str, to_date: str):
    scratch, exe = probe
    run = subprocess.run([exe, interval, from_date, to_date],
                         capture_output=True, text=True, timeout=10, cwd=scratch)
    assert run.returncode == 0, run.stdout + run.stderr
    chunks = []
    current = None
    for line in run.stdout.splitlines():
        parts = line.strip().split("|")
        if parts[0] == "chunk":
            chunks.append(tuple(parts[1:]))
        elif parts[0] == "current":
            current = parts[1]
    return chunks, current


def test_non_daily_minute_intervals_pad_the_terminal_query_but_not_output():
    probe = _compile_probe()
    if probe is None:
        return
    try:
        for value in (2, 5, 1440):
            chunks, _ = _run_probe(probe, "minute:%d" % value, "20260930", "20260930")
            assert chunks == [("20260930", "20261002", "20261001")], (value, chunks)

        chunks, _ = _run_probe(probe, "minute:5", "20260928", "20260930")
        assert chunks == [("20260928", "20261002", "20261001")], chunks
    finally:
        shutil.rmtree(probe[0], ignore_errors=True)


def test_day_and_day_chunked_intervals_keep_their_existing_query_shape():
    probe = _compile_probe()
    if probe is None:
        return
    try:
        chunks, _ = _run_probe(probe, "day:1", "20260930", "20260930")
        assert chunks == [("20260930", "20261001", "20261001")], chunks

        chunks, _ = _run_probe(probe, "minute:1", "20260930", "20260930")
        assert chunks == [("20260930", "20261001", "20261001"),
                          ("20261001", "20261002", "20261001")], chunks

        chunks, _ = _run_probe(probe, "tick:1", "20260930", "20260930")
        assert chunks == [("20260930", "20261001", "20261001"),
                          ("20261001", "20261002", "20261001")], chunks
    finally:
        shutil.rmtree(probe[0], ignore_errors=True)


def test_export_current_date_is_clamped_to_the_inclusive_end_and_used():
    source = _read_source()
    assert "job.Current = Data_ExportCurrentDate(job, chunk.Item1);" in source, \
        "the worker must use the clamped display date, not the raw terminal query start"

    probe = _compile_probe()
    if probe is None:
        return
    try:
        _, current = _run_probe(probe, "minute:1", "20260930", "20260930")
        assert current == "20260930", current
    finally:
        shutil.rmtree(probe[0], ignore_errors=True)
