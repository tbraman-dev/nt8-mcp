// NT8Bridge.DataExport.cs — read-only exports of bars already saved in NinjaTrader's repository.
// Part of the NT8Bridge AddOn (core: NT8Bridge.cs; data module: NT8Bridge.Data.cs).
//
// POST /data/export queues one job; GET /data/export/{id} polls it; DELETE cancels it.
// The export deliberately omits LookupPolicies.Provider: a hole in the saved store is a hole
// in the export, never a silent historical download. It changes no chart and touches no order,
// position or account. Output files are unique per job and are never overwritten.

#region Using declarations
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using NinjaTrader.Cbi;
#endregion

namespace NinjaTrader.NinjaScript.AddOns
{
	public partial class NT8Bridge
	{
		private static readonly object Data_exportGate = new object();
		private static readonly Dictionary<string, Data_ExportJob> Data_exportJobs = new Dictionary<string, Data_ExportJob>(StringComparer.OrdinalIgnoreCase);
		private static int Data_exportCounter;
		private static bool Data_exportWorkerActive;
		private static Thread Data_exportThread;
		private static readonly TimeSpan Data_ExportRequestTimeout = TimeSpan.FromMinutes(30);

		private sealed class Data_ExportJob
		{
			public string			Id;
			public volatile string	State = "queued";		// queued|running|done|error|cancelled
			public volatile bool	Cancel;
			public bool				Committing;
			public volatile string	Current;
			public long				Rows;					// worker-owned; read with Interlocked.Read
			public long				Bytes;					// worker-owned; read with Interlocked.Read

			public string			InstrumentName = "";
			public string			ResolvedName = "";
			public Instrument		Instrument;
			public string			Kind = "minute";
			public int				Value = 1;
			public string			MarketDataType = "Last";
			public DateTime			From, To;
			public string			Format = "csv";
			public string			OutDir = "";
			public string			ProvenanceLabel = "";

			public string			Path, PartialPath, ProvenancePath, Sha256, Error;
			public DateTime			FirstTime = DateTime.MinValue, LastTime = DateTime.MinValue;
			public DateTime			QueuedAt = DateTime.Now, StartedAt, FinishedAt;
		}

		private sealed class Data_ExportLoadGate
		{
			public readonly object Sync = new object();
			public bool Abandoned;
		}

		private sealed class Data_ExportWriter
		{
			public StreamWriter Writer;
			public Data_ExportJob Job;
			public bool FirstJson = true;
			public DateTime MaxWrittenTime = DateTime.MinValue;
			public bool SkippingOverlap;

			private static string Num(double v)
			{
				return double.IsNaN(v) || double.IsInfinity(v) ? "" : v.ToString("R", CultureInfo.InvariantCulture);
			}

			/// <summary>Write bars inside the requested exact window. NinjaTrader can answer with rows outside it,
			/// so the boundary is enforced here instead of trusting Count.</summary>
			public void WriteBars(Data.Bars bars, DateTime startInclusive, DateTime endExclusive)
			{
				bool firstInChunk = true;
				for (int i = 0; i < bars.Count; i++)
				{
					DateTime t = bars.GetTime(i);
					if (t < startInclusive || t >= endExclusive) continue;

					// NinjaTrader answers a Monday request with the Sunday-evening open of Monday's
					// session. The Sunday calendar-day request has already written those rows. Skip that
					// repeated prefix by the high-water mark, but never skip same-timestamp ticks inside
					// one series: equal times are legitimate distinct trades there.
					if (firstInChunk)
					{
						firstInChunk = false;
						if (MaxWrittenTime != DateTime.MinValue && t <= MaxWrittenTime) SkippingOverlap = true;
					}
					if (SkippingOverlap)
					{
						if (t <= MaxWrittenTime) continue;
						SkippingOverlap = false;
					}
					else if (MaxWrittenTime != DateTime.MinValue && t < MaxWrittenTime)
					{
						SkippingOverlap = true;
						continue;
					}
					string ts = t.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture);
					double o = bars.GetOpen(i), h = bars.GetHigh(i), l = bars.GetLow(i), c = bars.GetClose(i), v = bars.GetVolume(i);
					if (Job.Format == "csv")
					{
						Writer.Write(ts); Writer.Write(',');
						Writer.Write(Num(o)); Writer.Write(',');
						Writer.Write(Num(h)); Writer.Write(',');
						Writer.Write(Num(l)); Writer.Write(',');
						Writer.Write(Num(c)); Writer.Write(',');
						Writer.Write(Num(v)); Writer.Write('\n');
					}
					else
					{
						if (!FirstJson) Writer.Write(",\n");
						FirstJson = false;
						Writer.Write("{\"time\":"); Writer.Write(Q(ts));
						Writer.Write(",\"open\":"); Writer.Write(D(o));
						Writer.Write(",\"high\":"); Writer.Write(D(h));
						Writer.Write(",\"low\":"); Writer.Write(D(l));
						Writer.Write(",\"close\":"); Writer.Write(D(c));
						Writer.Write(",\"volume\":"); Writer.Write(D(v));
						Writer.Write('}');
					}
					Interlocked.Increment(ref Job.Rows);
					if (Job.FirstTime == DateTime.MinValue) Job.FirstTime = t;
					Job.LastTime = t;
					if (t > MaxWrittenTime) MaxWrittenTime = t;
				}
			}
		}

		/// <summary>Parse "minute:1", "tick:1" or "day:1" (the bare kind means value 1). Tick exports are
		/// deliberately 1-tick only: larger tick bars cannot be day-chunked without changing which input ticks
		/// form each output bar, and an unchunked multi-month tick load is not a safe memory shape.</summary>
		private static bool Data_ExportParseInterval(string text, out string kind, out int value, out string error)
		{
			kind = null; value = 1; error = null;
			var m = System.Text.RegularExpressions.Regex.Match((text ?? "").Trim().ToLowerInvariant(), @"^(minute|tick|day)(?::(\d+))?$");
			if (!m.Success) { error = "interval must be minute[:N], tick[:1] or day[:1]"; return false; }
			kind = m.Groups[1].Value;
			if (m.Groups[2].Success && !int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
			{ error = "interval value must be a positive integer"; return false; }
			if (value < 1) { error = "interval value must be a positive integer"; return false; }
			if (kind == "tick" && value != 1) { error = "tick export currently supports only tick:1, the raw saved tick series"; return false; }
			if (kind == "day" && value != 1) { error = "day export supports only day:1"; return false; }
			if (kind == "minute" && value > 1440) { error = "minute interval value must be 1..1440"; return false; }
			return true;
		}

		private static string Data_ExportSafeName(string s)
		{
			var invalid = Path.GetInvalidFileNameChars();
			var sb = new System.Text.StringBuilder((s ?? "").Length);
			foreach (char c in s ?? "")
			{
				if (char.IsWhiteSpace(c) || Array.IndexOf(invalid, c) >= 0) sb.Append('_');
				else if (c == '#') sb.Append('x');
				else sb.Append(c);
			}
			return sb.ToString().Trim('_');
		}

		private static string Data_ExportDefaultDir()
		{
			return Path.Combine(Core.Globals.UserDataDir, "NT8Bridge", "exports");
		}

		private static bool Data_ExportFullyQualifiedPath(string path)
		{
			if (string.IsNullOrEmpty(path)) return false;
			if (path.StartsWith("\\\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return true;
			return path.Length >= 3 && ((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z'))
				&& path[1] == ':' && (path[2] == '\\' || path[2] == '/');
		}

		private static Data_ExportJob Data_ExportFind(string id)
		{
			lock (Data_exportGate) { Data_ExportJob j; return Data_exportJobs.TryGetValue(id, out j) ? j : null; }
		}

		/// <summary>Validate on the HTTP thread and answer 202. No provider/exposure guard is needed: the job reads
		/// the local repository only. The one-job-at-a-time rule is deliberate because a large tick export is disk
		/// and memory heavy even when every row is already on disk.</summary>
		private static string Data_ExportStart(string body, ref int status)
		{
			Dictionary<string, object> req;
			try { req = ParseJson(body) as Dictionary<string, object>; }
			catch (Exception ex) { return Err(ref status, 400, "bad JSON body: " + ex.Message); }
			if (req == null) return Err(ref status, 400, "body must be a JSON object");

			try
			{
				string name = (JGetStr(req, "instrument", null) ?? "").Trim();
				if (name.Length == 0) return Err(ref status, 400, "instrument is required");
				Instrument inst = null;
				try { inst = Instrument.GetInstrument(name); } catch (Exception ex) { return Err(ref status, 400, "instrument '" + name + "': " + Deep(ex)); }
				if (inst == null) return Err(ref status, 400, "unknown instrument '" + name + "'");

				string kind; int value; string intervalError;
				string interval = JGetStr(req, "interval", "minute:1");
				if (!Data_ExportParseInterval(interval, out kind, out value, out intervalError)) return Err(ref status, 400, intervalError);

				DateTime from, to;
				if (!Data_TryDay(JGetStr(req, "from", ""), out from)) return Err(ref status, 400, "from must be YYYYMMDD");
				if (!Data_TryDay(JGetStr(req, "to", ""), out to)) return Err(ref status, 400, "to must be YYYYMMDD");
				string rp = RangeProblem(from, to);
				if (rp != null) return Err(ref status, 400, rp);
				int days = (int)(to.Date - from.Date).TotalDays + 1;
				if (kind == "tick" && days > 400)
					return Err(ref status, 400, "tick export range is " + days + " days; split it into ranges of at most 400 days");
				if (kind != "tick" && days > 3650)
					return Err(ref status, 400, "export range is " + days + " days; split it into ranges of at most 3650 days");

				string format = (JGetStr(req, "format", "csv") ?? "").Trim().ToLowerInvariant();
				if (format != "csv" && format != "json") return Err(ref status, 400, "format must be csv|json");

				string marketDataType = (JGetStr(req, "marketDataType", "Last") ?? "").Trim();
				Data.MarketDataType parsedMarketDataType;
				try
				{
					if (!Enum.GetNames(typeof(Data.MarketDataType)).Any(n => string.Equals(n, marketDataType, StringComparison.OrdinalIgnoreCase)))
						return Err(ref status, 400, "marketDataType must be a NinjaTrader MarketDataType name such as Last|Bid|Ask");
					parsedMarketDataType = (Data.MarketDataType)Enum.Parse(typeof(Data.MarketDataType), marketDataType, true);
				}
				catch { return Err(ref status, 400, "marketDataType must be a NinjaTrader MarketDataType name such as Last|Bid|Ask"); }
				marketDataType = parsedMarketDataType.ToString();

				string outDir = (JGetStr(req, "outDir", "") ?? "").Trim();
				outDir = outDir.Length == 0 ? Data_ExportDefaultDir() : Environment.ExpandEnvironmentVariables(outDir);
				if (!Data_ExportFullyQualifiedPath(outDir)) return Err(ref status, 400, "outDir must be a fully qualified Windows path (X:\\... or \\\\server\\share)");
				try { outDir = Path.GetFullPath(outDir); }
				catch (Exception ex) { return Err(ref status, 400, "outDir is not a valid path: " + ex.Message); }

				var job = new Data_ExportJob
				{
					InstrumentName = name, ResolvedName = inst.FullName, Instrument = inst, Kind = kind, Value = value,
					MarketDataType = marketDataType, From = from.Date, To = to.Date, Format = format,
					OutDir = outDir, ProvenanceLabel = (JGetStr(req, "provenanceLabel", "") ?? "").Trim(),
					QueuedAt = DateTime.Now
				};
				job.Id = "e" + Interlocked.Increment(ref Data_exportCounter);
				var t = new Thread(() => Data_ExportRun(job)) { IsBackground = true, Name = "NT8Bridge-export-" + job.Id };
				lock (Data_exportGate)
				{
					bool busy = Data_exportWorkerActive;
					foreach (var runningJob in Data_exportJobs.Values)
						if (runningJob.State == "queued" || runningJob.State == "running") busy = true;
					if (busy)
					{
						status = 409;
						return Obj(P("error", Q("another data export is queued or running — poll it or cancel it first")));
					}
					Data_exportJobs[job.Id] = job;
					Data_exportWorkerActive = true;
					Data_exportThread = t;
				}
				try { t.Start(); }
				catch (Exception ex)
				{
					lock (Data_exportGate)
					{
						Data_exportJobs.Remove(job.Id);
						Data_exportWorkerActive = false;
						if (ReferenceEquals(Data_exportThread, t)) Data_exportThread = null;
					}
					return Err(ref status, 500, "could not start data export worker: " + ex.Message);
				}
				Log("data export " + job.Id + " queued " + job.InstrumentName + " " + interval + " "
					+ job.From.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".." + job.To.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
					+ " -> " + outDir);
				status = 202;
				return Obj(P("id", Q(job.Id)), P("state", Q("queued")), P("outDir", Q(outDir)));
			}
			catch (BadRequestException ex) { return Err(ref status, 400, ex.Message); }
		}

		private static string Data_ExportCancel(string id, ref int status)
		{
			var job = Data_ExportFind(id);
			if (job == null) return Err(ref status, 404, "no data export '" + id + "'");
			bool committing = false;
			lock (Data_exportGate)
			{
				if (job.State == "queued")
				{
					job.Cancel = true;
					job.State = "cancelled"; job.Error = "cancelled by DELETE"; job.FinishedAt = DateTime.Now;
				}
				else if (job.State == "running")
				{
					if (job.Committing) committing = true;
					else job.Cancel = true;
				}
			}
			if (committing)
			{
				status = 409;
				return Obj(P("error", Q("data export is already committing and cannot be cancelled")), P("state", Q(job.State)));
			}
			return Obj(P("ok", "true"), P("state", Q(job.State)), P("cancelRequested", job.Cancel ? "true" : "false"));
		}

		private static void Data_ExportCancelAll(string why)
		{
			Data_ExportJob[] all;
			lock (Data_exportGate) all = Data_exportJobs.Values.ToArray();
			foreach (var j in all)
			{
				j.Cancel = true;
				lock (Data_exportGate)
					if (j.State == "queued" && !j.Committing)
					{
						j.State = "cancelled"; j.Error = why; j.FinishedAt = DateTime.Now;
					}
			}
		}

		private static void Data_ExportJoinShutdown()
		{
			Thread t;
			lock (Data_exportGate) t = Data_exportThread;
			if (t == null || ReferenceEquals(t, Thread.CurrentThread)) return;
			try
			{
				if (t.Join(3000))
					lock (Data_exportGate) if (ReferenceEquals(Data_exportThread, t)) Data_exportThread = null;
			}
			catch { }
		}

		private static string Data_ExportStatus(string id, ref int status)
		{
			var job = Data_ExportFind(id);
			if (job == null) return Err(ref status, 404, "no data export '" + id + "'");
			return Data_ExportJobJson(job);
		}

		private static string Data_ExportJobJson(Data_ExportJob job)
		{
			long rows = Interlocked.Read(ref job.Rows), bytes = Interlocked.Read(ref job.Bytes);
			return Obj(
				P("id", Q(job.Id)), P("state", Q(job.State)),
				P("instrument", Q(job.InstrumentName)),
				P("instrumentResolved", Q(job.ResolvedName)),
				P("interval", Q(job.Kind + ":" + job.Value.ToString(CultureInfo.InvariantCulture))),
				P("marketDataType", Q(job.MarketDataType)),
				P("from", Q(job.From.ToString("yyyyMMdd", CultureInfo.InvariantCulture))),
				P("to", Q(job.To.ToString("yyyyMMdd", CultureInfo.InvariantCulture))),
				P("format", Q(job.Format)), P("outDir", Q(job.OutDir)),
				P("path", Q(job.Path)), P("partialPath", Q(job.PartialPath)), P("provenancePath", Q(job.ProvenancePath)),
				P("rows", I(rows)), P("bytes", I(bytes)),
				P("firstTime", Q(job.FirstTime == DateTime.MinValue ? null : job.FirstTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture))),
				P("lastTime", Q(job.LastTime == DateTime.MinValue ? null : job.LastTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture))),
				P("sha256", Q(job.Sha256)), P("error", Q(job.Error)), P("current", Q(job.Current)),
				P("cancelRequested", job.Cancel ? "true" : "false"),
				P("savedOnly", "true"), P("lookupPolicy", Q("Repository")),
				P("timeNote", Q("bar times are written exactly as NinjaTrader's loaded Bars series returns them; no timezone conversion is applied")),
				P("queuedAt", Tm(job.QueuedAt)), P("startedAt", Tm(job.StartedAt)), P("finishedAt", Tm(job.FinishedAt)),
				P("provenanceLabel", Q(job.ProvenanceLabel)));
		}

		private static string Data_ExportFileName(Data_ExportJob job)
		{
			return Data_ExportSafeName(job.InstrumentName) + "_"
				+ job.Kind + "-" + job.Value.ToString(CultureInfo.InvariantCulture) + "_"
				+ job.From.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-"
				+ job.To.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "_"
				+ Data_ExportSafeName(job.MarketDataType) + "_" + job.Id
				+ "-" + job.QueuedAt.ToUniversalTime().ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture) + "Z." + job.Format;
		}

		/// <summary>1-minute and 1-tick series can be day-chunked without changing bar boundaries. Other minute
		/// values are loaded in one request because cutting the request window can change which input minutes form
		/// an output bar. Day bars are already session objects and are loaded in one request too.
		/// Tuple items are queryFrom, queryEndExclusive and outputEndExclusive. The extra terminal query is
		/// deliberate: a Monday-Friday request returns that session's prior evening, so only the next calendar
		/// day's request exposes evening rows stamped on the inclusive `to` date. Minute values loaded in one
		/// request pad their query end by one day for the same reason, while output still ends at endExclusive.
		/// The writer filters those rows to the caller's exact calendar window and removes any repeated overlap prefix.</summary>
		private static List<Tuple<DateTime, DateTime, DateTime>> Data_ExportChunks(Data_ExportJob job, DateTime endExclusive)
		{
			var chunks = new List<Tuple<DateTime, DateTime, DateTime>>();
			bool daily = job.Kind == "tick" || (job.Kind == "minute" && job.Value == 1);
			if (!daily)
			{
				DateTime queryEnd = job.Kind == "minute" ? endExclusive.AddDays(1) : endExclusive;
				chunks.Add(Tuple.Create(job.From, queryEnd, endExclusive));
				return chunks;
			}
			for (var d = job.From.Date; d < endExclusive; d = d.AddDays(1))
			{
				DateTime queryEnd = d.AddDays(1);
				DateTime outputEnd = queryEnd < endExclusive ? queryEnd : endExclusive;
				chunks.Add(Tuple.Create(d, queryEnd, outputEnd));
			}
			chunks.Add(Tuple.Create(endExclusive, endExclusive.AddDays(1), endExclusive));
			return chunks;
		}

		private static string Data_ExportCurrentDate(Data_ExportJob job, DateTime chunkStart)
		{
			DateTime shown = chunkStart.Date > job.To.Date ? job.To.Date : chunkStart.Date;
			return shown.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
		}

		/// <summary>One repository-only Bars.GetBars request, written as it answers. The same 16-argument public
		/// loader the backtest uses, but with LookupPolicies.Repository only: Provider is deliberately absent.</summary>
		private static bool Data_ExportLoad(Data_ExportJob job, Data.BarsPeriod bp, Data.TradingHours th,
			DateTime from, DateTime endExclusive, DateTime outputEndExclusive, Data_ExportWriter output, out string error)
		{
			error = null;
			ErrorCode ec = ErrorCode.NoError;
			string emsg = null, writeError = null;
			try
			{
				var abandoned = new Data_ExportLoadGate();
				using (var done = new ManualResetEventSlim(false))
				{
					Data.Bars.GetBars(job.Instrument, bp, from, endExclusive.AddTicks(-1), th,
						false, false, false, false,
						LookupPolicies.Repository, MergePolicy.DoNotMerge,
						false, null, false, null,
						(b, code, msg, state) =>
						{
							lock (abandoned.Sync)
							{
								if (abandoned.Abandoned) return;
								ec = code; emsg = msg;
								try { if (code == ErrorCode.NoError && b != null) output.WriteBars(b, job.From, outputEndExclusive); }
								catch (Exception ex) { writeError = Deep(ex); }
								try { done.Set(); } catch { }
							}
						});
					var deadline = DateTime.UtcNow + Data_ExportRequestTimeout;
					for (;;)
					{
						if (done.Wait(TimeSpan.FromMilliseconds(250))) break;
						if (job.Cancel || !running)
						{
							lock (abandoned.Sync) abandoned.Abandoned = true;
							error = "cancelled";
							return false;
						}
						if (DateTime.UtcNow >= deadline)
						{
							lock (abandoned.Sync) abandoned.Abandoned = true;
							error = "repository did not answer in " + Data_ExportRequestTimeout.TotalMinutes.ToString("F0", CultureInfo.InvariantCulture) + " minutes";
							return false;
						}
					}
				}
			}
			catch (Exception ex) { error = Deep(ex); return false; }
			if (writeError != null) { error = writeError; return false; }
			if (ec != ErrorCode.NoError)
			{
				error = ec + (string.IsNullOrEmpty(emsg) ? "" : " " + emsg);
				return false;
			}
			return true;
		}

		private static string Data_ExportSha256(string path)
		{
			using (var sha = System.Security.Cryptography.SHA256.Create())
			using (var fs = File.OpenRead(path))
				return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
		}

		private static void Data_ExportWriteProvenance(Data_ExportJob job)
		{
			long rows = Interlocked.Read(ref job.Rows), bytes = Interlocked.Read(ref job.Bytes);
			string json = Obj(
				P("schema", Q("nt8-bars-provenance-v1")),
				P("exportId", Q(job.Id)),
				P("createdUtc", TmUtc(DateTime.UtcNow)),
				P("instrument", Q(job.InstrumentName)),
				P("instrumentResolved", Q(job.ResolvedName)),
				P("interval", Q(job.Kind + ":" + job.Value.ToString(CultureInfo.InvariantCulture))),
				P("marketDataType", Q(job.MarketDataType)),
				P("from", Q(job.From.ToString("yyyyMMdd", CultureInfo.InvariantCulture))),
				P("to", Q(job.To.ToString("yyyyMMdd", CultureInfo.InvariantCulture))),
				P("format", Q(job.Format)),
				P("path", Q(job.Path)),
				P("rows", I(rows)), P("bytes", I(bytes)), P("sha256", Q(job.Sha256)),
				P("firstTime", Q(job.FirstTime == DateTime.MinValue ? null : job.FirstTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture))),
				P("lastTime", Q(job.LastTime == DateTime.MinValue ? null : job.LastTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture))),
				P("provenanceLabel", Q(job.ProvenanceLabel)),
				P("source", Obj(
					P("store", Q("NinjaTrader Bars repository/cache")),
					P("lookupPolicy", Q("Repository")),
					P("providerAccess", Q("none requested; holes in the saved store remain holes in the export")),
					P("orders", Q("none")),
					P("chartChanges", Q("none")),
					P("addonVersion", Q(Version)),
					P("nt8Version", Q(Core.Globals.ProductVersion)),
					P("machine", Q(Environment.MachineName)))),
				P("timeNote", Q("bar times are written exactly as NinjaTrader's loaded Bars series returns them; no timezone conversion is applied")));
			string partialProvenance = job.ProvenancePath + ".partial";
			using (var pfs = new FileStream(partialProvenance, FileMode.CreateNew, FileAccess.Write, FileShare.None))
			using (var pw = new StreamWriter(pfs, new System.Text.UTF8Encoding(false)))
				pw.Write(json + "\n");
			File.Move(partialProvenance, job.ProvenancePath);
		}

		private static void Data_ExportRun(Data_ExportJob job)
		{
			job.StartedAt = DateTime.Now;
			lock (Data_exportGate) if (job.State == "queued" && !job.Cancel) job.State = "running";
			string terminalState = null;
			try
			{
				if (job.Cancel || !running || job.State != "running")
				{
					if (string.IsNullOrEmpty(job.Error)) job.Error = "cancelled";
					terminalState = "cancelled";
				}
				else
				{
					Directory.CreateDirectory(job.OutDir);
					string finalPath = Path.Combine(job.OutDir, Data_ExportFileName(job));
					job.PartialPath = finalPath + ".partial";
					job.ProvenancePath = finalPath + ".provenance.json";
					if (File.Exists(finalPath)) throw new IOException("refusing to overwrite existing file " + finalPath);
					if (File.Exists(job.ProvenancePath)) throw new IOException("refusing to overwrite existing provenance " + job.ProvenancePath);

					var bp = new Data.BarsPeriod
					{
						BarsPeriodType = Data_PeriodType(job.Kind),
						Value = job.Value,
						MarketDataType = (Data.MarketDataType)Enum.Parse(typeof(Data.MarketDataType), job.MarketDataType, true)
					};
					var th = job.Instrument.MasterInstrument.TradingHours;
					DateTime endExclusive = job.To.Date.AddDays(1);
					long bytes = 0;

					using (var fs = new FileStream(job.PartialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
					using (var writer = new StreamWriter(fs, new System.Text.UTF8Encoding(false), 65536))
					{
						var output = new Data_ExportWriter { Writer = writer, Job = job };
						if (job.Format == "csv")
							writer.Write("time,open,high,low,close,volume\n");
						else
						{
							writer.Write("{\"schema\":\"nt8-bars-v1\",\"instrument\":"); writer.Write(Q(job.InstrumentName));
							writer.Write(",\"interval\":"); writer.Write(Q(job.Kind + ":" + job.Value.ToString(CultureInfo.InvariantCulture)));
							writer.Write(",\"marketDataType\":"); writer.Write(Q(job.MarketDataType));
							writer.Write(",\"timeNote\":\"bar times are written exactly as NinjaTrader's loaded Bars series returns them; no timezone conversion is applied\",\"bars\":[\n");
						}

						foreach (var chunk in Data_ExportChunks(job, endExclusive))
						{
							if (job.Cancel || !running) break;
							job.Current = Data_ExportCurrentDate(job, chunk.Item1);
							string loadError;
							if (!Data_ExportLoad(job, bp, th, chunk.Item1, chunk.Item2, chunk.Item3, output, out loadError))
								throw new Exception("chunk " + job.Current + ": " + loadError);
						}

						if (!job.Cancel && running)
						{
							if (job.Format == "json")
							{
								writer.Write("\n],\"rows\":"); writer.Write(Interlocked.Read(ref job.Rows).ToString(CultureInfo.InvariantCulture));
								writer.Write(",\"savedOnly\":true,\"lookupPolicy\":\"Repository\"}\n");
							}
							writer.Flush();
							bytes = fs.Length;
						}
					}

					bool mayCommit = false;
					lock (Data_exportGate)
					{
						if (!job.Cancel && running && job.State == "running")
						{
							job.Committing = true;
							mayCommit = true;
						}
					}
					if (!mayCommit)
					{
						if (string.IsNullOrEmpty(job.Error)) job.Error = "cancelled";
						terminalState = "cancelled";
					}
					else
					{
						File.Move(job.PartialPath, finalPath);	// finalPath embeds the unique job id; no overwrite
						job.Path = finalPath;
						Interlocked.Exchange(ref job.Bytes, new FileInfo(finalPath).Length);
						if (bytes > 0 && Interlocked.Read(ref job.Bytes) != bytes) throw new IOException("final byte count changed during commit");
						job.Sha256 = Data_ExportSha256(finalPath);
						Data_ExportWriteProvenance(job);
						terminalState = "done";
					}
				}
			}
			catch (Exception ex)
			{
				if (string.IsNullOrEmpty(job.Error)) job.Error = Deep(ex);
				terminalState = !job.Committing && (job.Cancel || !running) ? "cancelled" : "error";
				Log("data export " + job.Id + ": " + ex);
			}
			finally
			{
				string finalState;
				lock (Data_exportGate)
				{
					job.Current = null;
					job.FinishedAt = DateTime.Now;
					if (job.State == "queued" || job.State == "running")
						job.State = terminalState ?? (job.Cancel || !running ? "cancelled" : "error");
					finalState = job.State;
					Data_exportWorkerActive = false;
					if (ReferenceEquals(Data_exportThread, Thread.CurrentThread)) Data_exportThread = null;
				}
				Log("data export " + job.Id + " " + finalState + " rows=" + Interlocked.Read(ref job.Rows).ToString(CultureInfo.InvariantCulture));
			}
		}
	}
}
