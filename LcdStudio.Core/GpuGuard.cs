using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace LcdStudio.Core;

/// <summary>A program GPU Guard thinks is worth a look, with the reasons it found.</summary>
public sealed class GuardFinding
{
	public uint Pid { get; init; }

	public string Exe { get; init; } = "";

	public string Name { get; init; } = "";

	/// <summary>Where the program file is ("" when Windows wouldn't say).</summary>
	public string Path { get; init; } = "";

	/// <summary>"Suspicious" (worth acting on) or "Watch" (unusual, probably fine).</summary>
	public string Level { get; set; } = "Watch";

	public int Score { get; set; }

	public List<string> Reasons { get; set; } = new List<string>();

	public float PeakGpu { get; set; }

	public float PeakVram { get; set; }

	public DateTime FirstSeen { get; init; } = DateTime.Now;

	public DateTime LastSeen { get; set; } = DateTime.Now;

	/// <summary>The game that was running when it was first seen ("" when none).</summary>
	public string DuringGame { get; init; } = "";

	public bool Running { get; set; } = true;

	/// <summary>When its process started, to tell it from a new process given the same id.</summary>
	public DateTime FirstSeenStart { get; init; }

	public bool Suspicious => Level == "Suspicious";

	/// <summary>Its file is in Windows' own folders (such a process is never paused or ended when it is a core one).</summary>
	public bool InWindows { get; set; }

	/// <summary>Paused by LumaLi (Pause it): it holds its memory but does no work until resumed or ended.</summary>
	public bool Paused { get; set; }

	public string CommandLine { get; set; } = "";

	/// <summary>The program that started it ("powershell.exe (C:\...)"), when known.</summary>
	public string Parent { get; set; } = "";

	/// <summary>Remote addresses it was seen connected to ("203.0.113.5:3333").</summary>
	public List<string> Connections { get; set; } = new List<string>();

	/// <summary>What starts it with Windows, in words, when looked up.</summary>
	public List<string> Startup { get; set; } = new List<string>();

	/// <summary>Flagged for what it is (a miner's name or file, a pool, a disguise), not only for how it behaves: never trusted by a click.</summary>
	public bool ByIdentity { get; set; }

	/// <summary>The trust key: the program's path, or its file name when the path is unknown.</summary>
	public string Key => Path.Length > 0 ? Path : Exe;

	/// <summary>One sentence for a notice.</summary>
	public string Sentence()
	{
		string where = Path.Length > 0 ? $" ({Path})" : "";
		string when = DuringGame.Length > 0 ? $" while you played {DuringGame}" : "";
		string peak = $"At its peak it used {PeakGpu:0}% of the GPU and {(PeakVram >= 1f ? PeakVram.ToString("0.0") + " GB" : (PeakVram * 1024f).ToString("0") + " MB")} of graphics memory";
		return $"{Name}{where}: {string.Join("; ", Reasons.Take(3))}. {peak}, first seen at {FirstSeen:HH:mm}{when}.";
	}
}

/// <summary>
/// GPU Guard: watches for programs that use the graphics card behind your back, such as crypto miners that start
/// when a game does, or spyware with a GPU payload. It doesn't look for known files the way an antivirus does. It
/// looks at how each background process behaves on the card, and where it comes from:
/// - what it is: a known miner's name, or a command line that points at a mining pool;
/// - how it hides: heavy compute work (how miners run) with no window, a Windows process name such as svchost running
///   from outside Windows, going quiet the moment Task Manager or Process Explorer opens (a common miner trick that
///   LumaLi can see, because it watches from its own screen), working the card while you're away from the PC;
/// - where it lives: an unsigned program, or one in Temp, Downloads, a Roaming folder or the Recycle Bin;
/// - when it started: within three minutes of your game.
/// Each sign adds to a score; a process must keep using the card for three samples in a row before its behaviour counts,
/// so a short burst never raises a flag. Nothing is sent anywhere, and nothing is ended without you asking.
/// </summary>
public sealed class GpuGuard
{
	private sealed class Proc
	{
		public string Path = "", CommandLine = "";

		public DateTime Started;

		public bool? Signed;

		public bool InWindows;

		public int Busy;

		public float LastGpu;

		public int AwayUse;

		public bool HidFromMonitor, WorkedWhileAway;

		/// <summary>Its program's file name (from its path when known, so a reused process id can't mislead) and shown name.</summary>
		public string Exe = "", Name = "";

		/// <summary>Its GPU share over the last three samples, and the most it used just before a monitoring tool opened.</summary>
		public readonly float[] Recent = new float[3];

		public float PeakBeforeMonitor;

		/// <summary>When LumaLi first saw it use the card.</summary>
		public DateTime TrackedAt = DateTime.Now;

		/// <summary>Rhythm: busy while you were away and not yet seen to stop when you came back; how often it did.</summary>
		public bool AwayWorking;

		public int StopsWhenYouReturn;

		/// <summary>It went quiet while a monitoring tool was open; it came back the moment the tool closed.</summary>
		public bool QuietWhileMonitored, ResumedAfterMonitor;

		/// <summary>What the file says it is when that is a miner ("XMRig 6.21"), and a pool its config file names.</summary>
		public string MinerFile = "", ConfigPool = "";

		/// <summary>The graphics memory it held last time it was in the sample, and the most it has held.</summary>
		public float LastVram, PeakVram;

		/// <summary>The program that started it: its file name and path ("" when unknown or exited).</summary>
		public string ParentExe = "", ParentPath = "";

		/// <summary>The maker the file claims, when it is one that always signs its programs ("Microsoft").</summary>
		public string Maker = "";

		/// <summary>A connection it made to a port mining pools use ("203.0.113.5:3333"), and every remote it was seen at.</summary>
		public string PoolConnection = "";

		public readonly List<string> Remotes = new List<string>();

		/// <summary>What starts it with Windows (looked up once it is flagged; null until known).</summary>
		public List<string>? Startup;

		/// <summary>Samples in a row it worked the card while LumaLi had it paused.</summary>
		public int WorkWhilePaused;

		/// <summary>It has been recorded as a finding, so its startup entries are worth looking up.</summary>
		public bool Recorded;

		public void Push(float gpu)
		{
			Recent[0] = Recent[1];
			Recent[1] = Recent[2];
			Recent[2] = gpu;
			LastGpu = gpu;
		}
	}

	private readonly Dictionary<(uint Pid, DateTime Started), Proc> _procs = new Dictionary<(uint, DateTime), Proc>();

	private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool?> _signedByPath = new System.Collections.Concurrent.ConcurrentDictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Whether the file is signed, when known. Checking a signature can take a moment (a big file, a cold disk), so it
	/// runs on the thread pool; until it answers the file is neither "signed" nor "unsigned" to the scoring.
	/// </summary>
	/// <summary>The latest signature verdict per path, whatever version of the file it was.</summary>
	private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _lastSigned = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

	private bool? SignedLater(string path)
	{
		// keyed by the file's version (written, size) too: a file swapped for another is checked again
		string key = path;
		try
		{
			var fi = new FileInfo(path);
			if (!fi.Exists)
			{
				// gone or renamed while it runs: what was known about it stands; a file that deleted itself before it
				// could be checked can't show a signature, so it counts as unsigned
				return _lastSigned.TryGetValue(path, out bool last) ? last : false;
			}
			key = $"{path}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}";
		}
		catch
		{
		}
		if (_signedByPath.TryGetValue(key, out bool? known))
		{
			return known;
		}
		if (_signedByPath.Count > 2000)
		{
			_signedByPath.Clear();
		}
		if (_signedByPath.TryAdd(key, null))
		{
			System.Threading.Tasks.Task.Run(() =>
			{
				bool signed = IsSigned(path);
				_signedByPath[key] = signed;
				_lastSigned[path] = signed;
			});
		}
		return null;
	}

	private readonly List<GuardFinding> _findings = new List<GuardFinding>();

	/// <summary>This sample's TCP connections by process (null when not read).</summary>
	private Dictionary<uint, List<(string Remote, int Port)>>? _connections;

	private readonly HashSet<string> _logged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	private bool _monitorWasOpen;

	/// <summary>Programs the user said are theirs (paths or file names): never flagged.</summary>
	/// <summary>The programs the user trusts (a copy, taken under the settings lock).</summary>
	public Func<List<TrustedProgram>> TrustedList { get; set; } = () => new List<TrustedProgram>();

	/// <summary>Trusted programs whose file changed since (path → when it was noticed): they are judged again, and say so.</summary>
	private readonly HashSet<string> _trustLapsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Whether the file is one the user trusts, and still the same file. Only the sensor thread hashes (once per file
	/// version); elsewhere a file not hashed yet counts as trusted, since the user has just said so.
	/// </summary>
	private bool Trusted(string path, bool mayHash)
	{
		if (path.Length == 0)
		{
			return false;
		}
		TrustedProgram? t = TrustedList().FirstOrDefault((TrustedProgram x) => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
		if (t == null)
		{
			return false;
		}
		string? hash = mayHash ? Hash(path) : CachedHash(path);
		if (hash == null || t.Sha256.Length == 0 || string.Equals(hash, t.Sha256, StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}
		lock (_trustLapsed)
		{
			if (_trustLapsed.Add(path))
			{
				Log.Write("gpu guard: trusted file changed since it was trusted: " + path);
			}
		}
		return false;
	}

	private static readonly Dictionary<string, (DateTime Written, long Length, string Hash)> Hashes = new Dictionary<string, (DateTime, long, string)>(StringComparer.OrdinalIgnoreCase);

	/// <summary>The file's SHA-256 (hex), worked out once per file version; null when it can't be read.</summary>
	public static string? Hash(string path)
	{
		try
		{
			var fi = new FileInfo(path);
			if (!fi.Exists)
			{
				return null;
			}
			lock (Hashes)
			{
				if (Hashes.TryGetValue(path, out var c) && c.Written == fi.LastWriteTimeUtc && c.Length == fi.Length)
				{
					return c.Hash;
				}
			}
			using FileStream f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f));
			lock (Hashes)
			{
				Hashes[path] = (fi.LastWriteTimeUtc, fi.Length, hash);
			}
			return hash;
		}
		catch
		{
			return null;
		}
	}

	private static string? CachedHash(string path)
	{
		lock (Hashes)
		{
			return Hashes.TryGetValue(path, out var c) ? c.Hash : null;
		}
	}

	/// <summary>Whether "It's mine, trust it" may be offered, and if not, why.</summary>
	public static string? WhyNotTrust(GuardFinding f)
	{
		if (f.Path.Length == 0)
		{
			return "Windows won't say which file this is, so it can't be trusted by its file. End it, or look it up in Task Manager.";
		}
		if (f.ByIdentity || !f.InWindows && WindowsNames.Contains(f.Exe) || Miners.Contains(f.Exe) || f.Exe.Contains("xmrig", StringComparison.OrdinalIgnoreCase))
		{
			return $"{f.Name} can't be trusted from here: it is a crypto miner (by its name, its file, or the pool it points at) or wears a Windows name outside Windows. If you mine on purpose, add an exclusion in your miner's own setup and turn GPU Guard off while it runs.";
		}
		return null;
	}

	/// <summary>Programs the user hid from the notices for this run.</summary>
	private readonly HashSet<string> _hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	/// <summary>Made-up findings for previews (--demo-gpu).</summary>
	public static List<GuardFinding>? Demo { get; set; }

	/// <summary>What GPU Guard has found this run, the most serious first (as of the last sample; cheap to read).</summary>
	public List<GuardFinding> Findings => Demo ?? (Enabled ? Volatile.Read(ref _current) : new List<GuardFinding>());

	/// <summary>Off: no findings and no levels are reported (set by <see cref="Sensors.GuardOn"/>).</summary>
	public bool Enabled { get; set; }

	private Dictionary<string, string> _levels = new Dictionary<string, string>();

	/// <summary>The level for an app as Pit Wall lists it (by its shown name), or null when nothing is flagged.</summary>
	public string? LevelFor(string appName)
	{
		if (Demo != null)
		{
			return Demo.FirstOrDefault((GuardFinding x) => x.Name == appName)?.Level;
		}
		return Enabled && Volatile.Read(ref _levels).TryGetValue(appName, out string? level) ? level : null;
	}

	public void Hide(GuardFinding f)
	{
		// every process of that program LumaLi paused goes on: their cards, and Resume buttons, go with this one
		ResumeWhere((GuardFinding x) => string.Equals(x.Key, f.Key, StringComparison.OrdinalIgnoreCase));
		lock (_findings)
		{
			_hidden.Add(f.Key);
		}
		Publish();
	}

	/// <summary>Call after the trusted list changed, so the screens drop the program at once.</summary>
	public void Refresh()
	{
		// a program just trusted: whatever LumaLi paused of it goes on before its cards go
		ResumeWhere((GuardFinding x) => Trusted(x.Path, mayHash: false));
		Publish();
	}

	/// <summary>Resumes the paused findings that match (taken under the lock, resumed outside it).</summary>
	private void ResumeWhere(Func<GuardFinding, bool> match)
	{
		List<GuardFinding> paused;
		lock (_findings)
		{
			paused = _findings.Where((GuardFinding x) => GuardForensics.IsPaused(x.Pid, x.FirstSeenStart) && match(x)).ToList();
		}
		foreach (GuardFinding x in paused)
		{
			x.Paused = true;
			Pause(x, false);
		}
	}

	private static readonly HashSet<string> Miners = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
	{
		"xmrig", "xmrig-cuda", "xmrig-nvidia", "xmrig-amd", "xmr-stak", "t-rex", "trex", "nbminer", "lolminer", "gminer", "miner", "phoenixminer",
		"ethminer", "nanominer", "teamredminer", "bzminer", "rigel", "srbminer", "srbminer-multi", "excavator", "nicehashminer", "nhqm",
		"cpuminer", "ccminer", "ethdcrminer64", "wildrig", "onezerominer", "kawpowminer", "minerd", "claymore", "z-enemy", "cryptodredge"
	};

	private static readonly string[] PoolWords = { "stratum+tcp", "stratum+ssl", "stratum2+tcp", "--donate-level", "--algo", "--pool", "--wallet", "nicehash", "randomx", "kawpow", "ethash", "etchash", "autolykos", "--coin" };

	/// <summary>Windows' own processes: a program with one of these names outside the Windows folder is pretending.</summary>
	private static readonly HashSet<string> WindowsNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
	{
		"svchost", "csrss", "lsass", "services", "smss", "winlogon", "wininit", "explorer", "dwm", "conhost", "rundll32", "taskhostw", "runtimebroker",
		"spoolsv", "sihost", "fontdrvhost", "ctfmon", "dllhost", "wmiprvse", "searchindexer", "audiodg", "taskmgr", "regsvr32", "system"
	};

	/// <summary>Tools people open to look for a busy process; some miners stop the moment one appears.</summary>
	private static readonly string[] Monitors =
	{
		"Taskmgr", "procexp", "procexp64", "procexp64a", "ProcessHacker", "SystemInformer", "perfmon", "resmon", "procmon", "procmon64",
		"HWiNFO64", "HWiNFO32", "GPU-Z", "OCCT", "aida64", "nvidia-smi"
	};

	private uint _lastFront, _frontBeforeMonitor;

	private DateTime _monitorClosedAt = DateTime.MinValue;

	private bool _monitorNowOpen;

	/// <summary>When GPU Guard started watching: "woke up after your game" needs it to have watched before the game began.</summary>
	private DateTime _watchingSince = DateTime.MaxValue;

	/// <summary>
	/// The timing of a program's work, sample by sample: whether it stops when you come back to the PC (and starts
	/// again when you leave), and whether it hides while a monitoring tool is open and comes back when it closes.
	/// </summary>
	private void Rhythm(Proc st, uint pid, float gpu, double away, DateTime now)
	{
		if (GuardForensics.QuietedByUs(pid, st.Started, now))
		{
			// LumaLi paused it (or just let it go): its going quiet or coming back is LumaLi's doing
			st.AwayWorking = false;
			st.QuietWhileMonitored = false;
			return;
		}
		if (away >= 60.0 && gpu >= 10f)
		{
			st.AwayWorking = true;
		}
		else if (st.AwayWorking && away < 10.0)
		{
			// you just came back: an honest program carries on, a hiding one stops at once
			if (gpu < 2f)
			{
				st.StopsWhenYouReturn++;
			}
			st.AwayWorking = false;
		}
		if (_monitorNowOpen && st.PeakBeforeMonitor >= 10f && gpu < 2f)
		{
			st.QuietWhileMonitored = true;
		}
		if (!_monitorNowOpen && st.QuietWhileMonitored && (now - _monitorClosedAt).TotalSeconds <= 12.0 && gpu >= 10f)
		{
			st.ResumedAfterMonitor = true;
		}
		if (!_monitorNowOpen && (now - _monitorClosedAt).TotalSeconds > 12.0)
		{
			st.QuietWhileMonitored = false;
		}
	}

	/// <summary>
	/// Whether going quiet when a monitoring tool opens can count against it. Opening Task Manager takes the focus, and
	/// plenty of honest programs pause when they lose it (the game you were in, a wallpaper engine), so the program that
	/// was in front, and a signed one in a normal place or Windows' own, are given the benefit of the doubt.
	/// </summary>
	private bool MayHide(Proc st, uint pid)
	{
		if (pid == _frontBeforeMonitor || GuardForensics.QuietedByUs(pid, st.Started, DateTime.Now))
		{
			return false;
		}
		bool vouched = st.Signed == true && !st.InWindows && OddFolder(st.Path).Length == 0 || st.InWindows && !Disguised(st.Exe, st);
		return !vouched;
	}

	/// <summary>When a monitoring tool last appeared; for a few samples after it, a process that drops to nothing is noticed.</summary>
	private DateTime _monitorOpenedAt = DateTime.MinValue;

	/// <summary>Looks at a fresh sample. gameStarted is when the game in front started (null without a game).</summary>
	public void Tick(GpuAppsSnapshot snap, string gameName, DateTime? gameStarted)
	{
		var cost = Stopwatch.StartNew();
		try
		{
			TickCore(snap, gameName, gameStarted);
		}
		finally
		{
			LastTickMs = cost.Elapsed.TotalMilliseconds;
		}
	}

	/// <summary>Writes findings to the log and gpu-guard.txt (off for --bench, which only measures).</summary>
	public bool WriteLog { get; set; } = true;

	/// <summary>How long the last sample's checks took (ms), for --bench and to slow down on a slow PC.</summary>
	public double LastTickMs { get; private set; }

	private void TickCore(GpuAppsSnapshot snap, string gameName, DateTime? gameStarted)
	{
		DateTime now = DateTime.Now;
		if (_watchingSince == DateTime.MaxValue)
		{
			_watchingSince = now;
		}
		// one list of every process per sample: the monitoring tools, and the program behind each window
		var exeByPid = new Dictionary<uint, string>();
		var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (Process proc in Process.GetProcesses())
		{
			try
			{
				exeByPid[(uint)proc.Id] = proc.ProcessName;
				running.Add(proc.ProcessName);
			}
			catch
			{
			}
			finally
			{
				proc.Dispose();
			}
		}
		bool monitorOpen = Monitors.Any(running.Contains);
		bool monitorJustOpened = monitorOpen && !_monitorWasOpen;
		bool monitorJustClosed = !monitorOpen && _monitorWasOpen;
		_monitorWasOpen = monitorOpen;
		if (monitorJustOpened)
		{
			_monitorOpenedAt = now;
		}
		if (monitorJustClosed)
		{
			_monitorClosedAt = now;
		}
		// the counters average the seconds between samples, so a pause shows fully a sample or two later
		bool monitorRecent = (now - _monitorOpenedAt).TotalSeconds <= 12.0;
		_monitorNowOpen = monitorOpen;
		double away = IdleSeconds();
		uint front = ForegroundPid();
		// an app counts as having a window when any of its processes has one (a browser's GPU process has none itself,
		// and its window belongs to a process that may not touch the card at all)
		// matched by the program's full path, so a miner calling itself chrome.exe doesn't borrow Chrome's window
		var windowedExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (uint pid in WindowPids())
		{
			string path = ImagePath(pid);
			if (path.Length > 0)
			{
				windowedExes.Add(path);
			}
			else if (exeByPid.TryGetValue(pid, out string? exe))
			{
				windowedExes.Add(exe);
			}
		}
		var inSample = new Dictionary<(uint, DateTime), GpuProc>();
		foreach (GpuProc p in snap.Procs)
		{
			inSample[(p.Pid, p.Started)] = p;
		}

		// the moment a monitoring tool opens, remember how busy each process was just before
		if (monitorJustOpened)
		{
			_frontBeforeMonitor = _lastFront;
			foreach (Proc st in _procs.Values)
			{
				st.PeakBeforeMonitor = st.Recent.Max();
			}
		}
		if (!monitorOpen)
		{
			_lastFront = front;
		}
		// who is connected where: once per sample, only while something is being watched
		_connections = null;
		if (_procs.Count > 0 || snap.Procs.Any((GpuProc x) => !x.IsGame && x.Gpu >= 3f))
		{
			try
			{
				_connections = GuardForensics.Connections();
			}
			catch
			{
			}
		}
		var judged = new HashSet<(uint, DateTime)>();
		foreach (GpuProc p in snap.Procs)
		{
			if (p.IsGame || p.Pid == (uint)Environment.ProcessId || p.Exe.Length == 0)
			{
				continue;
			}
			var key = (p.Pid, p.Started);
			_procs.TryGetValue(key, out Proc? known);
			bool minerName = IsMinerName(p.Exe) || known != null && IsMinerName(known.Exe);
			if (p.Gpu < 3f && p.Vram < 0.3f && !minerName && known == null)
			{
				continue;
			}
			Proc st = known ?? (_procs[key] = Inspect(p.Pid, p.Started, p.Exe, p.Name));
			judged.Add(key);
			st.Push(p.Gpu);
			Rhythm(st, p.Pid, p.Gpu, away, now);
			st.LastVram = p.Vram;
			st.PeakVram = Math.Max(st.PeakVram, p.Vram);
			Assess(p, st, key, windowedExes, front, away, monitorRecent, gameName, gameStarted, now);
		}
		// tracked processes that dropped out of the sample: they did nothing on the card this time
		foreach (var (key, st) in _procs.ToList())
		{
			if (judged.Contains(key))
			{
				continue;
			}
			st.Push(0f);
			Rhythm(st, key.Item1, 0f, away, now);
			st.Busy = 0;
			st.AwayUse = 0;
			if (monitorRecent && st.PeakBeforeMonitor >= 15f && !HasWindow(st, key.Item1, windowedExes, front) && MayHide(st, key.Item1) && Alive(key.Item1, key.Item2))
			{
				// it went to nothing the moment a monitoring tool opened: judged on what it did before
				st.HidFromMonitor = true;
				var ghost = new GpuProc { Pid = key.Item1, Started = key.Item2, Exe = st.Exe, Name = st.Name, Gpu = 0f, Vram = st.LastVram };
				Assess(ghost, st, key, windowedExes, front, away, monitorRecent, gameName, gameStarted, now);
			}
		}
		// processes that have gone: forget their state; their findings stay, marked as no longer running
		foreach (var gone in _procs.Keys.Where((k) => !inSample.ContainsKey(k) && !Alive(k.Item1, k.Item2)).ToList())
		{
			_procs.Remove(gone);
		}
		lock (_findings)
		{
			foreach (GuardFinding f in _findings)
			{
				// still in the counters, or still alive: Windows may refuse to open it (elevated, protected) yet it runs
				f.Running = inSample.ContainsKey((f.Pid, f.FirstSeenStart)) || Alive(f.Pid, f.FirstSeenStart);
				if (!f.Running)
				{
					GuardForensics.Forget(f.Pid, f.FirstSeenStart);
				}
				f.Paused = f.Running && GuardForensics.IsPaused(f.Pid, f.FirstSeenStart);
			}
		}
		Publish();
	}

	/// <summary>Scores one process for this sample and records it when it crosses a level.</summary>
	private void Assess(GpuProc p, Proc st, (uint, DateTime) key, HashSet<string> windowedExes, uint front, double away, bool monitorRecent, string gameName, DateTime? gameStarted, DateTime now)
	{
		bool storeApp = st.Path.StartsWith(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps") + "\\", StringComparison.OrdinalIgnoreCase);
		if (st.Path.Length > 0 && !st.InWindows && !storeApp)
		{
			// asked every sample (a cached answer, keyed by the file's version), so a file replaced under a running name is seen
			st.Signed = SignedLater(st.Path) ?? st.Signed;
		}
		// a process LumaLi paused can't work; if it does, two samples in a row well after the pause (the counters average
		// over the samples), something else resumed it
		DateTime pausedAt = GuardForensics.PausedAt(p.Pid, st.Started);
		if (pausedAt != DateTime.MinValue && (now - pausedAt).TotalSeconds > 10.0 && p.Gpu >= 5f)
		{
			if (++st.WorkWhilePaused >= 2)
			{
				GuardForensics.ResumedElsewhere(p.Pid, st.Started);
				st.WorkWhilePaused = 0;
			}
		}
		else
		{
			st.WorkWhilePaused = 0;
		}
		bool busyNow = p.Gpu >= 5f || p.Vram >= 0.5f;
		st.Busy = busyNow ? st.Busy + 1 : 0;
		// the window in front is someone at play or at work (a game LumaLi can't see the frame rate of, too)
		bool hasWindow = HasWindow(st, p.Pid, windowedExes, front);
		if (monitorRecent && st.PeakBeforeMonitor >= 15f && p.Gpu < 2f && !hasWindow && MayHide(st, p.Pid))
		{
			st.HidFromMonitor = true;
		}
		// working the card while nobody is at the PC, sample after sample (a controller doesn't count as input, so a
		// windowed program or the one in front never counts)
		st.AwayUse = away >= 180.0 && gameName.Length == 0 && p.Gpu >= 15f && !hasWindow ? st.AwayUse + 1 : 0;
		if (st.AwayUse >= 3)
		{
			st.WorkedWhileAway = true;
		}
		if (_connections != null && _connections.TryGetValue(p.Pid, out var conns))
		{
			if (st.PoolConnection.Length == 0)
			{
				st.PoolConnection = GuardForensics.PoolConnection(conns);
			}
			foreach (var (remote, port) in conns)
			{
				string ep = remote + ":" + port;
				if (st.Remotes.Count < 16 && !st.Remotes.Contains(ep))
				{
					st.Remotes.Add(ep);
				}
			}
		}
		if (st.Recorded && st.Startup == null && st.Path.Length > 0)
		{
			st.Startup = GuardForensics.StartupLater(st.Path);
		}
		if (Trusted(st.Path, mayHash: true))
		{
			return;
		}
		bool minerName = IsMinerName(st.Exe) || IsMinerName(p.Exe);
		var (score, reasons) = Judge(p, st, hasWindow, minerName, gameStarted, _watchingSince);
		bool lapsed;
		lock (_trustLapsed)
		{
			lapsed = _trustLapsed.Contains(st.Path);
		}
		if (lapsed && score > 0)
		{
			score += 20;
			reasons.Insert(0, "the file changed since you trusted it");
		}
		string level = Level(score);
		// behaviour needs three samples in a row; what a program is (its name, pool, disguise) counts at once
		bool sustained = st.Busy >= 3 || st.HidFromMonitor || st.StopsWhenYouReturn >= 3;
		bool byIdentity = minerName || PoolWord(st.CommandLine) != null || Disguised(st.Exe, st) || st.MinerFile.Length > 0 || st.ConfigPool.Length > 0;
		if (level.Length == 0 || !(sustained || byIdentity))
		{
			return;
		}
		Record(p, st, level, score, reasons, gameName, now);
	}

	/// <summary>Whether the program has a visible window (any of its processes), or is the one in front.</summary>
	private static bool HasWindow(Proc st, uint pid, HashSet<string> windowed, uint front) =>
		pid == front || (st.Path.Length > 0 ? windowed.Contains(st.Path) : windowed.Contains(st.Exe));

	/// <summary>A process's program file, or "" when Windows won't say.</summary>
	private static string ImagePath(uint pid)
	{
		IntPtr h = OpenProcess(0x1000, false, pid);
		if (h == IntPtr.Zero)
		{
			return "";
		}
		try
		{
			var sb = new StringBuilder(1024);
			int size = sb.Capacity;
			return QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString() : "";
		}
		finally
		{
			CloseHandle(h);
		}
	}

	private static bool IsMinerName(string exe) => exe.Length > 0 && (Miners.Contains(exe) || exe.Contains("xmrig", StringComparison.OrdinalIgnoreCase));

	/// <summary>A Monero wallet address (95 characters starting with 4 or 8), the usual payload of a hidden miner.</summary>
	private static readonly System.Text.RegularExpressions.Regex Wallet = new(@"(?<![1-9A-HJ-NP-Za-km-z])[48][0-9AB][1-9A-HJ-NP-Za-km-z]{93}(?![1-9A-HJ-NP-Za-km-z])", System.Text.RegularExpressions.RegexOptions.Compiled);

	/// <summary>A pool given in short form, "-o host:3333", with a port mining pools use.</summary>
	private static readonly System.Text.RegularExpressions.Regex ShortPool = new(@"(?:^|\s)(?:-o|--url)[\s=]+\S+:(3333|4444|5555|7777|14444|14433|10128|10343|20128|45700)\b", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

	/// <summary>Why the command line looks like a miner's (a pool word, a pool port, a wallet), or null.</summary>
	private static string? PoolWord(string commandLine)
	{
		if (commandLine.Length == 0)
		{
			return null;
		}
		string? word = PoolWords.FirstOrDefault((string w) => commandLine.Contains(w, StringComparison.OrdinalIgnoreCase));
		if (word != null)
		{
			return $"\"{word}\"";
		}
		var port = ShortPool.Match(commandLine);
		if (port.Success)
		{
			return $"a pool on port {port.Groups[1].Value}";
		}
		return Wallet.IsMatch(commandLine) ? "a Monero wallet address" : null;
	}

	/// <summary>The findings and the per-app levels the screens read, rebuilt once per sample instead of on every frame.</summary>
	private void Publish()
	{
		// built and published under the lock, so a list made earlier (a sample) never replaces one made later (Hide, Trust)
		lock (_findings)
		{
			List<GuardFinding> list = _findings.Where((GuardFinding f) => !_hidden.Contains(f.Key) && !Trusted(f.Path, mayHash: false)).OrderByDescending((GuardFinding f) => f.Suspicious).ThenByDescending((GuardFinding f) => f.Running).ThenByDescending((GuardFinding f) => f.Score).ToList();
			var levels = new Dictionary<string, string>();
			foreach (GuardFinding f in list.Where((GuardFinding x) => x.Running))
			{
				if (!levels.ContainsKey(f.Name) || f.Suspicious)
				{
					levels[f.Name] = f.Level;
				}
			}
			Volatile.Write(ref _current, list);
			Volatile.Write(ref _levels, levels);
		}
	}

	private List<GuardFinding> _current = new List<GuardFinding>();

	/// <summary>Forgets everything (GPU Guard turned off): nothing stale stays on a screen.</summary>
	public void Clear()
	{
		// nothing LumaLi paused stays frozen once its Resume button is gone
		ResumePaused();
		lock (_findings)
		{
			_findings.Clear();
			_logged.Clear();
			Volatile.Write(ref _current, new List<GuardFinding>());
			Volatile.Write(ref _levels, new Dictionary<string, string>());
		}
		_procs.Clear();
		_monitorWasOpen = false;
		_monitorOpenedAt = DateTime.MinValue;
		_watchingSince = DateTime.MaxValue;
	}

	/// <summary>
	/// Ends the flagged process, only if it is still the very process that was flagged: the check and the end go
	/// through one handle, so its id can't be handed to another program in between. Returns an error, or null.
	/// </summary>
	public static string? End(GuardFinding f)
	{
		if (f.FirstSeenStart == default)
		{
			return "Windows doesn't let LumaLi look into this process, so it can't be sure it is still the same one. End it in Task Manager (run as administrator).";
		}
		if (f.InWindows && GuardForensics.Critical.Contains(f.Exe))
		{
			return $"{f.Exe} is part of Windows itself: ending it would stop the PC.";
		}
		IntPtr h = OpenProcess(0x0001 | 0x1000, false, f.Pid); // PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION
		if (h == IntPtr.Zero)
		{
			int err = Marshal.GetLastWin32Error();
			return err == 87 ? "It has already exited." : "Windows didn't let LumaLi end it. Run LumaLi as administrator, or end it in Task Manager.";
		}
		try
		{
			if (!GetProcessTimes(h, out long created, out _, out _, out _) || DateTime.FromFileTime(created) != f.FirstSeenStart)
			{
				return "It has already exited (another program now has its process id, and was left alone).";
			}
			if (!TerminateProcess(h, 1))
			{
				return "Windows didn't let LumaLi end it. Run LumaLi as administrator, or end it in Task Manager.";
			}
			f.Running = false;
			return null;
		}
		finally
		{
			CloseHandle(h);
		}
	}

	/// <summary>Resumes every process LumaLi paused (GPU Guard turned off, LumaLi closing).</summary>
	public static void ResumePaused()
	{
		try
		{
			int n = GuardForensics.ResumeAll();
			if (n > 0)
			{
				Log.Write($"gpu guard: resumed {n} paused program(s)");
			}
		}
		catch
		{
		}
	}

	/// <summary>Pauses the flagged process (or resumes it), only if it is still the very one. Returns an error, or null.</summary>
	public static string? Pause(GuardFinding f, bool pause) => GuardForensics.Pause(f, pause);

	/// <summary>Writes everything known about the finding to a file in LumaLi's folder and returns its path. Off the UI thread.</summary>
	public static string SaveEvidence(GuardFinding f) => GuardForensics.SaveEvidence(f);

	private void Record(GpuProc p, Proc st, string level, int score, List<string> reasons, string gameName, DateTime now)
	{
		lock (_findings)
		{
			GuardFinding? f = _findings.FirstOrDefault((GuardFinding x) => x.Pid == p.Pid && x.FirstSeenStart == st.Started);
			if (f == null)
			{
				f = new GuardFinding { Pid = p.Pid, Exe = st.Exe, Name = st.Name, Path = st.Path, DuringGame = gameName, FirstSeenStart = st.Started };
				_findings.Add(f);
				if (_findings.Count > 50)
				{
					// the oldest one LumaLi hasn't paused (a paused one keeps its Resume button)
					int old = _findings.FindIndex((GuardFinding x) => !x.Paused);
					_findings.RemoveAt(old >= 0 ? old : 0);
				}
			}
			bool raised = f.Level != "Suspicious" && level == "Suspicious";
			f.Level = level == "Suspicious" || f.Level == "Suspicious" ? "Suspicious" : level;
			f.Score = Math.Max(f.Score, score);
			if (reasons.Count >= f.Reasons.Count)
			{
				f.Reasons = reasons;
			}
			// a program that went quiet is flagged for what it did before: that is its peak
			f.PeakGpu = Math.Max(f.PeakGpu, st.HidFromMonitor ? Math.Max(p.Gpu, st.PeakBeforeMonitor) : p.Gpu);
			f.PeakVram = Math.Max(f.PeakVram, Math.Max(p.Vram, st.PeakVram));
			f.LastSeen = now;
			f.InWindows = st.InWindows;
			f.CommandLine = st.CommandLine;
			f.Parent = st.ParentExe.Length > 0 ? $"{st.ParentExe}.exe ({st.ParentPath})" : "";
			f.Connections = st.Remotes.ToList();
			f.Startup = st.Startup?.ToList() ?? new List<string>();
			f.Paused = GuardForensics.IsPaused(f.Pid, f.FirstSeenStart);
			f.ByIdentity = st.MinerFile.Length > 0 || st.ConfigPool.Length > 0 || PoolWord(st.CommandLine) != null || IsMinerName(st.Exe) || Disguised(st.Exe, st);
			st.Recorded = true;
			if ((_logged.Add(f.Key + "|" + f.Level) || raised) && WriteLog)
			{
				string line = $"gpu guard: {f.Level}: {st.Exe} (pid {p.Pid}) score {score}: {string.Join("; ", reasons)}; {p.Gpu:0}% GPU, {p.Vram:0.00} GB; {st.Path}";
				Log.Write(line);
				try
				{
					Directory.CreateDirectory(Store.Folder);
					File.AppendAllText(System.IO.Path.Combine(Store.Folder, "gpu-guard.txt"), $"{now:yyyy-MM-dd HH:mm:ss} {line[11..]}{Environment.NewLine}command line: {st.CommandLine}{Environment.NewLine}{(f.Parent.Length > 0 ? "started by: " + f.Parent + Environment.NewLine : "")}{(st.Remotes.Count > 0 ? "connected to: " + string.Join(", ", st.Remotes) + Environment.NewLine : "")}");
				}
				catch
				{
				}
			}
		}
	}

	/// <summary>The score and the reasons, in plain words.</summary>
	private static (int Score, List<string> Reasons) Judge(GpuProc p, Proc st, bool hasWindow, bool minerName, DateTime? gameStarted, DateTime watchingSince)
	{
		int score = 0;
		var why = new List<string>();
		void Add(int points, string reason)
		{
			score += points;
			why.Add(reason);
		}
		if (minerName)
		{
			Add(80, $"its name is a crypto miner's ({st.Exe})");
		}
		else if (st.Exe.Contains("miner", StringComparison.OrdinalIgnoreCase))
		{
			Add(45, "\"miner\" is in its name");
		}
		string? pool = PoolWord(st.CommandLine);
		if (pool != null)
		{
			Add(80, $"its command line points at a mining pool ({pool})");
		}
		if (st.MinerFile.Length > 0 && !minerName)
		{
			Add(80, $"the file is {st.MinerFile}, renamed to {st.Exe}.exe");
		}
		if (st.ConfigPool.Length > 0 && pool == null)
		{
			Add(60, $"the config file beside it points at {st.ConfigPool}");
		}
		if (Disguised(st.Exe, st))
		{
			Add(60, $"named like the Windows process {st.Exe}, but not in Windows");
		}
		if (st.HidFromMonitor)
		{
			Add(60, "it went quiet the moment Task Manager opened");
		}
		bool hostCompute = !hasWindow && p.Compute >= 10f && p.Compute >= p.ThreeD && GuardForensics.Hosts.Contains(st.Exe);
		if (hostCompute)
		{
			Add(40, $"{st.Exe} runs code for other programs, and here it does heavy compute work on the card");
		}
		if (!hasWindow && p.Compute >= 10f && p.Compute >= p.ThreeD)
		{
			Add(40, $"heavy compute work ({p.Compute:0}%) with no window, the way miners run");
		}
		else if (!hasWindow && p.Gpu >= 10f)
		{
			Add(20, $"it uses {p.Gpu:0}% of the GPU with no window");
		}
		if (!hasWindow && p.Vram >= 1f)
		{
			Add(15, $"it holds {p.Vram:0.0} GB of graphics memory with no window");
		}
		// timing signs count only for programs nothing vouches for: a screensaver or an app that pauses on focus loss is
		// signed and installed in a normal place
		bool vouchedFile = st.Signed == true && !st.InWindows && OddFolder(st.Path).Length == 0 || st.InWindows && !Disguised(st.Exe, st);
		bool screensaver = st.Path.EndsWith(".scr", StringComparison.OrdinalIgnoreCase);
		if (!vouchedFile && !screensaver && st.StopsWhenYouReturn >= 3)
		{
			Add(50, $"it stops the moment you touch the PC and starts again when you leave (seen {st.StopsWhenYouReturn} times)");
		}
		if (!vouchedFile && st.ResumedAfterMonitor)
		{
			Add(20, "it came back right after Task Manager closed");
		}
		if (!vouchedFile && !hasWindow && gameStarted.HasValue && watchingSince < gameStarted.Value && st.Started != default && (st.Started - gameStarted.Value).TotalSeconds < -120.0)
		{
			double woke = (st.TrackedAt - gameStarted.Value).TotalSeconds;
			if (woke >= 0.0 && woke <= 180.0 && (p.Compute >= 10f || p.Gpu >= 10f))
			{
				Add(20, $"it sat idle, then started working the card {woke:0} s after your game started");
			}
		}
		if (st.PoolConnection.Length > 0 && pool == null)
		{
			Add(40, $"it is connected to {st.PoolConnection}, a port mining pools use");
		}
		if (st.Maker.Length > 0 && st.Signed == false && !st.InWindows)
		{
			Add(40, $"its file says it is made by {st.Maker}, but it isn't signed ({st.Maker} signs its programs)");
		}
		// who started it and what starts it ask "who made this?", which a valid signature already answers
		bool unsigned = st.Signed == false && !st.InWindows;
		string parentOdd = st.ParentPath.Length > 0 ? OddFolder(st.ParentPath) : "";
		int cut = st.ParentPath.LastIndexOf('\\');
		string parentDir = cut > 0 ? st.ParentPath[..cut] : "";
		// a launcher beside its worker, in its own folder; not one sitting loose in Temp or Downloads, where anything lands
		string parentFolder = parentDir[(parentDir.LastIndexOf('\\') + 1)..];
		bool looseRoot = parentFolder.Equals("Temp", StringComparison.OrdinalIgnoreCase) || parentFolder.Equals("Downloads", StringComparison.OrdinalIgnoreCase)
			|| parentFolder.Equals("Public", StringComparison.OrdinalIgnoreCase) || parentFolder.Equals("ProgramData", StringComparison.OrdinalIgnoreCase)
			|| parentFolder.Equals("Roaming", StringComparison.OrdinalIgnoreCase) || parentFolder.Equals("Local", StringComparison.OrdinalIgnoreCase)
			|| parentFolder.StartsWith("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) || parentDir.Contains("\\$Recycle.Bin", StringComparison.OrdinalIgnoreCase);
		bool parentAtHome = parentDir.Length > 0 && !looseRoot && st.Path.StartsWith(parentDir + "\\", StringComparison.OrdinalIgnoreCase);
		if (unsigned && !hasWindow && st.ParentExe.Length > 0 && GuardForensics.ScriptParents.Contains(st.ParentExe))
		{
			Add(15, $"a script started it ({st.ParentExe})");
		}
		else if (unsigned && parentOdd.Length > 0 && parentOdd != "AppData\\Local" && !parentAtHome)
		{
			Add(15, $"a program in {parentOdd} started it ({st.ParentExe})");
		}
		if (unsigned && st.Startup != null && st.Startup.Count > 0)
		{
			Add(10, $"it starts with Windows through {st.Startup[0]}");
		}
		if (st.WorkedWhileAway)
		{
			Add(15, "it works the GPU while you're away from the PC");
		}
		if (!st.InWindows && st.Signed == false)
		{
			Add(20, "it isn't signed by a publisher");
		}
		string odd = OddFolder(st.Path);
		if (odd.Length > 0 && st.Signed != true)
		{
			Add(odd == "AppData\\Local" ? 10 : 20, $"it runs from {odd}");
		}
		if (st.Path.Length == 0 && p.Gpu >= 10f)
		{
			Add(10, "Windows won't say where it runs from");
		}
		if (gameStarted.HasValue && st.Started != default)
		{
			double after = (st.Started - gameStarted.Value).TotalSeconds;
			if (after >= -10.0 && after <= 180.0)
			{
				Add(15, $"it started {Math.Max(0, after):0} s after your game");
			}
		}
		// a signed program in a normal place, or Windows' own (in its folder, under its own name), is most likely what it
		// says; not when it carries a miner's name or a pool, or hid from Task Manager
		bool vouched = st.Signed == true && !st.InWindows && OddFolder(st.Path).Length == 0 || st.InWindows && !Disguised(st.Exe, st);
		if (vouched && score > 0 && pool == null && !minerName && !st.HidFromMonitor && st.MinerFile.Length == 0 && st.ConfigPool.Length == 0 && !hostCompute && st.PoolConnection.Length == 0)
		{
			score -= 20;
		}
		return (score, why);
	}

	/// <summary>
	/// Checks the scoring against the table in docs/PIT-WALL.md, for --test: each case is a made-up program and the
	/// score it must get. Returns (case, ok, detail) so a change to a weight shows up as a failing case, not a surprise.
	/// </summary>
	/// <summary>60 points or more is Suspicious, 35 or more is Watch.</summary>
	private static string Level(int score) => score >= 60 ? "Suspicious" : score >= 35 ? "Watch" : "";

	public static List<(string Name, bool Ok, string Detail)> SelfCheck()
	{
		var results = new List<(string, bool, string)>();
		DateTime game = new DateTime(2026, 1, 1, 20, 0, 0);
		DateTime before = game.AddMinutes(-10);
		const string ok = "C:\\Program Files\\Vendor\\app.exe";
		void Case(string name, int want, Action<Proc> setup, GpuProc? p = null, bool hasWindow = false, DateTime? gameStarted = null)
		{
			var st = new Proc { Exe = "app", Path = ok, Signed = false };
			setup(st);
			p ??= new GpuProc { Exe = st.Exe, Gpu = 0f };
			bool minerName = IsMinerName(st.Exe);
			var (score, why) = Judge(p, st, hasWindow, minerName, gameStarted, before);
			results.Add(($"guard: {name} scores {want}", score == want, $"got {score}: {string.Join("; ", why)}"));
		}
		var compute = new GpuProc { Gpu = 50f, Compute = 50f };
		var threeD = new GpuProc { Gpu = 30f, ThreeD = 30f };
		var vram = new GpuProc { Vram = 2f };
		// one sign at a time, on an unsigned program in a normal folder (unsigned: +20 in every case below)
		Case("an unsigned program", 20, st => { });
		Case("a signed program doing nothing", 0, st => st.Signed = true);
		Case("a miner's name", 100, st => st.Exe = "xmrig");
		Case("\"miner\" in the name", 65, st => st.Exe = "coolminer");
		Case("a pool word", 100, st => st.CommandLine = "app.exe -o stratum+tcp://pool:3333");
		Case("a pool port", 100, st => st.CommandLine = "app.exe -o pool.example:14444 -u x");
		Case("a dev server port is not a pool", 20, st => st.CommandLine = "app.exe --url localhost:8888");
		Case("a Monero wallet", 100, st => st.CommandLine = "app.exe -u 4" + new string('A', 94));
		Case("a renamed miner file", 100, st => st.MinerFile = "XMRig 6.21");
		Case("a config file pool", 80, st => st.ConfigPool = "pool.example:3333");
		Case("a disguised Windows name", 80, st => { st.Exe = "svchost"; st.Path = "C:\\Users\\x\\svchost.exe"; });
		Case("hid from Task Manager", 80, st => st.HidFromMonitor = true);
		Case("compute with no window", 60, st => { }, compute);
		Case("3D with no window", 40, st => { }, threeD);
		Case("3D in a window", 20, st => { }, threeD, hasWindow: true);
		Case("graphics memory with no window", 35, st => { }, vram);
		Case("stops when you return", 70, st => st.StopsWhenYouReturn = 3);
		Case("stops when you return, twice", 20, st => st.StopsWhenYouReturn = 2);
		Case("came back after Task Manager", 40, st => st.ResumedAfterMonitor = true);
		Case("worked while away", 35, st => st.WorkedWhileAway = true);
		Case("runs from Temp", 40, st => st.Path = "C:\\Users\\x\\AppData\\Local\\Temp\\app.exe");
		Case("runs from AppData\\Local", 30, st => st.Path = "C:\\Users\\x\\AppData\\Local\\app\\app.exe");
		Case("started 60 s after the game", 35, st => st.Started = game.AddSeconds(60), gameStarted: game);
		Case("started an hour before the game", 20, st => st.Started = game.AddHours(-1), gameStarted: game);
		Case("woke 60 s after the game", 60, st => { st.Started = game.AddHours(-1); st.TrackedAt = game.AddSeconds(60); }, threeD, gameStarted: game);
		// what started it, where it connects, what it claims, what starts it
		Case("connected to a pool port", 60, st => st.PoolConnection = "203.0.113.5:3333");
		Case("pool port and pool word count once", 100, st => { st.PoolConnection = "203.0.113.5:3333"; st.CommandLine = "app.exe --algo rx/0"; });
		Case("says Microsoft, unsigned", 60, st => st.Maker = "Microsoft");
		Case("says Microsoft, signed", 0, st => { st.Maker = "Microsoft"; st.Signed = true; });
		Case("says Microsoft, signature not checked yet", 0, st => { st.Maker = "Microsoft"; st.Signed = null; });
		Case("started by a script, no window", 35, st => st.ParentExe = "powershell");
		Case("started by a script, in a window", 20, st => st.ParentExe = "powershell", hasWindow: true);
		Case("started by a program in Temp", 35, st => { st.ParentExe = "setup"; st.ParentPath = "C:\\Users\\x\\AppData\\Local\\Temp\\setup.exe"; });
		Case("signed, started by a script: ignored", 0, st => { st.Signed = true; st.ParentExe = "powershell"; });
		Case("starts with Windows, unsigned", 30, st => st.Startup = new List<string> { "the scheduled task \"\\Updater\"" });
		Case("starts with Windows, signed", 0, st => { st.Signed = true; st.Startup = new List<string> { "the Run list" }; });
		Case("rundll32 doing compute", 80, st => { st.Exe = "rundll32"; st.Path = "C:\\Windows\\System32\\rundll32.exe"; st.InWindows = true; st.Signed = null; }, compute);
		Case("signed, connected to a pool port: no discount", 40, st => { st.Signed = true; st.PoolConnection = "203.0.113.5:3333"; });
		Case("signed in AppData\\Local, started by itself there", 0, st => { st.Signed = true; st.Path = "C:\\Users\\x\\AppData\\Local\\Programs\\Ollama\\ollama.exe"; st.ParentExe = "ollama"; st.ParentPath = "C:\\Users\\x\\AppData\\Local\\Programs\\Ollama\\ollama app.exe"; });
		Case("signed, started by cmd, no window: ignored", 0, st => { st.Signed = true; st.ParentExe = "cmd"; });
		Case("unsigned, started by its own launcher in Temp", 40, st => { st.Path = "C:\\Users\\x\\AppData\\Local\\Temp\\tool\\worker.exe"; st.ParentExe = "tool"; st.ParentPath = "C:\\Users\\x\\AppData\\Local\\Temp\\tool\\tool.exe"; });
		Case("unsigned, started by a dropper loose in Temp", 55, st => { st.Path = "C:\\Users\\x\\AppData\\Local\\Temp\\sub\\worker.exe"; st.ParentExe = "setup"; st.ParentPath = "C:\\Users\\x\\AppData\\Local\\Temp\\setup.exe"; });
		Case("no path, 3D with no window", 30, st => { st.Path = ""; st.Signed = null; }, threeD);
		results.Add(("guard: makers", GuardForensics.ClaimedMaker("Microsoft Corporation") == "Microsoft" && GuardForensics.ClaimedMaker("Advanced Micro Devices, Inc.") == "AMD" && GuardForensics.ClaimedMaker("AMD Inc.") == "AMD"
			&& GuardForensics.ClaimedMaker("Intel Corporation") == "Intel" && GuardForensics.ClaimedMaker("NVIDIA Corporation") == "NVIDIA" && GuardForensics.ClaimedMaker("Google LLC") == "Google"
			&& GuardForensics.ClaimedMaker("Amdocs") == "" && GuardForensics.ClaimedMaker("Intelligent Systems Co., Ltd.") == "" && GuardForensics.ClaimedMaker("IntelliCAD Technology Consortium") == "" && GuardForensics.ClaimedMaker("Contoso, a Microsoft partner") == "" && GuardForensics.ClaimedMaker("") == "", ""));
		results.Add(("guard: pool connections", GuardForensics.PoolConnection(new List<(string, int)> { ("10.0.0.2", 443), ("203.0.113.5", 14444) }) == "203.0.113.5:14444"
			&& GuardForensics.PoolConnection(new List<(string, int)> { ("127.0.0.1", 3333) }) == "" && GuardForensics.PoolConnection(new List<(string, int)> { ("192.168.1.20", 3333) }) == ""
			&& GuardForensics.PoolConnection(new List<(string, int)> { ("203.0.113.5", 7777) }) == "" && GuardForensics.PoolConnection(new List<(string, int)> { ("[fe80::1]", 3333) }) == "", ""));
		// what vouches for a program
		Case("signed, in a normal place, compute with no window", 20, st => st.Signed = true, compute);
		Case("signed, but stops when you return: timing ignored", 0, st => { st.Signed = true; st.StopsWhenYouReturn = 5; });
		Case("Windows' own, compute with no window", 20, st => { st.Exe = "svchost"; st.Path = "C:\\Windows\\System32\\svchost.exe"; st.InWindows = true; st.Signed = null; }, compute);
		Case("signed miner keeps its score", 80, st => { st.Signed = true; st.Exe = "xmrig"; });
		Case("signature not checked yet", 0, st => st.Signed = null);
		// what the thresholds make of typical cases
		Case("a renamed miner from Temp, busy, no window", 160, st => { st.MinerFile = "XMRig 6.21"; st.Path = "C:\\Users\\x\\AppData\\Local\\Temp\\updater.exe"; }, compute);
		Case("a signed game launcher in the background", 0, st => st.Signed = true, threeD, hasWindow: true);
		results.Add(("guard: levels at 60 and 35", Level(60) == "Suspicious" && Level(59) == "Watch" && Level(35) == "Watch" && Level(34) == "", $"{Level(60)}/{Level(59)}/{Level(35)}/{Level(34)}"));
		results.Add(("guard: odd folders", OddFolder("C:\\$Recycle.Bin\\a.exe") == "the Recycle Bin" && OddFolder("C:\\Users\\x\\Downloads\\a.exe") == "Downloads" && OddFolder(ok) == "", ""));
		return results;
	}

	private static bool Disguised(string exe, Proc st) => WindowsNames.Contains(exe) && st.Path.Length > 0 && !st.InWindows;

	private static string OddFolder(string path)
	{
		if (path.Length == 0)
		{
			return "";
		}
		string p = path.ToLowerInvariant();
		if (p.Contains("\\$recycle.bin\\"))
		{
			return "the Recycle Bin";
		}
		if (p.Contains("\\appdata\\local\\temp\\") || p.Contains("\\windows\\temp\\"))
		{
			return "a Temp folder";
		}
		if (p.Contains("\\downloads\\"))
		{
			return "Downloads";
		}
		if (p.Contains("\\users\\public\\"))
		{
			return "the Public folder";
		}
		if (p.Contains("\\appdata\\roaming\\"))
		{
			return "a Roaming folder";
		}
		if (p.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData).ToLowerInvariant() + "\\") && p.Count((char ch) => ch == '\\') <= 3)
		{
			return "ProgramData";
		}
		if (p.Contains("\\appdata\\local\\"))
		{
			return "AppData\\Local";
		}
		return "";
	}

	/// <summary>Its path, command line and signature, read once.</summary>
	private Proc Inspect(uint pid, DateTime started, string exe, string name)
	{
		var st = new Proc { Started = started, Exe = exe, Name = name };
		IntPtr h = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
		if (h != IntPtr.Zero)
		{
			try
			{
				var sb = new StringBuilder(1024);
				int size = sb.Capacity;
				if (QueryFullProcessImageNameW(h, 0, sb, ref size))
				{
					st.Path = sb.ToString();
				}
				st.CommandLine = CommandLine(h);
			}
			finally
			{
				CloseHandle(h);
			}
		}
		string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
		st.InWindows = st.Path.Length > 0 && (st.Path.StartsWith(System.IO.Path.Combine(win, "System32") + "\\", StringComparison.OrdinalIgnoreCase)
			|| st.Path.StartsWith(System.IO.Path.Combine(win, "SysWOW64") + "\\", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(System.IO.Path.GetDirectoryName(st.Path), win, StringComparison.OrdinalIgnoreCase)
			|| st.Path.StartsWith(System.IO.Path.Combine(win, "SystemApps") + "\\", StringComparison.OrdinalIgnoreCase));
		if (st.Path.Length > 0)
		{
			st.Exe = System.IO.Path.GetFileNameWithoutExtension(st.Path);
		}
		// Store (MSIX) apps carry no signature in the file: Windows checked the whole package when it was installed
		string apps = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps") + "\\";
		if (st.Path.StartsWith(apps, StringComparison.OrdinalIgnoreCase))
		{
			st.Signed = true;
		}
		else if (st.Path.Length > 0 && !st.InWindows)
		{
			st.Signed = SignedLater(st.Path);
		}
		if (st.Path.Length > 0 && !st.InWindows)
		{
			(st.MinerFile, st.ConfigPool, st.Maker) = Identity(st.Path, st.CommandLine);
		}
		try
		{
			var parent = GuardForensics.Parent(pid, started);
			if (parent != null)
			{
				st.ParentExe = parent.Value.Exe;
				st.ParentPath = parent.Value.Path;
			}
		}
		catch
		{
		}
		return st;
	}

	private readonly Dictionary<string, (DateTime Written, string Miner, string Pool, string Maker)> _identity = new Dictionary<string, (DateTime, string, string, string)>(StringComparer.OrdinalIgnoreCase);

	/// <summary>Words a miner's own version resource carries, whatever the file has been renamed to.</summary>
	private static readonly string[] MinerProducts =
	{
		"xmrig", "xmr-stak", "t-rex", "nbminer", "lolminer", "gminer", "phoenixminer", "ethminer", "nanominer", "teamredminer", "bzminer",
		"srbminer", "nicehash", "excavator", "wildrig", "ccminer", "cpuminer", "kawpowminer", "onezerominer", "cryptodredge", "z-enemy", "rigel miner"
	};

	/// <summary>
	/// What a program file really is: a miner's name in its version resource (a renamed XMRig still says XMRig), and a
	/// mining pool in the config file beside it (config.json, or the one --config names). Read once per file version.
	/// </summary>
	private (string Miner, string Pool, string Maker) Identity(string path, string commandLine)
	{
		DateTime written = default;
		try
		{
			written = File.GetLastWriteTimeUtc(path);
		}
		catch
		{
		}
		if (_identity.TryGetValue(path, out var known) && known.Written == written)
		{
			return (known.Miner, known.Pool, known.Maker);
		}
		string miner = "", pool = "", maker = "";
		try
		{
			FileVersionInfo v = FileVersionInfo.GetVersionInfo(path);
			maker = GuardForensics.ClaimedMaker(v.CompanyName ?? "");
			foreach (string? field in new[] { v.OriginalFilename, v.InternalName, v.ProductName, v.FileDescription, v.CompanyName })
			{
				string f = (field ?? "").ToLowerInvariant();
				string? hit = MinerProducts.FirstOrDefault((string m) => f.Contains(m, StringComparison.Ordinal));
				if (hit != null)
				{
					string product = (v.ProductName ?? v.FileDescription ?? hit).Trim();
					miner = (product.Length is > 0 and <= 40 ? product : hit) + (string.IsNullOrWhiteSpace(v.ProductVersion) ? "" : " " + v.ProductVersion!.Trim());
					break;
				}
			}
		}
		catch
		{
		}
		try
		{
			string dir = System.IO.Path.GetDirectoryName(path) ?? "";
			var configs = new List<string> { System.IO.Path.Combine(dir, "config.json") };
			var named = System.Text.RegularExpressions.Regex.Match(commandLine, @"(?:--config[= ]|\s-c\s+)""?([^""\s]+\.json)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
			if (named.Success)
			{
				string c = named.Groups[1].Value;
				configs.Insert(0, System.IO.Path.IsPathRooted(c) ? c : System.IO.Path.Combine(dir, c));
			}
			foreach (string c in configs)
			{
				var fi = new FileInfo(c);
				if (!fi.Exists || fi.Length > 65536)
				{
					continue;
				}
				string text = File.ReadAllText(c);
				if (!text.Contains("\"pools\"", StringComparison.OrdinalIgnoreCase) && !text.Contains("stratum", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				var url = System.Text.RegularExpressions.Regex.Match(text, @"""url""\s*:\s*""([^""]{3,120})""");
				pool = url.Success ? url.Groups[1].Value : "a mining pool";
				break;
			}
		}
		catch
		{
		}
		if (_identity.Count > 500)
		{
			_identity.Clear();
		}
		_identity[path] = (written, miner, pool, maker);
		return (miner, pool, maker);
	}

	/// <summary>The process's command line, through NtQueryInformationProcess (ProcessCommandLineInformation, Windows 8.1+).</summary>
	private static string CommandLine(IntPtr h)
	{
		try
		{
			NtQueryInformationProcess(h, 60, IntPtr.Zero, 0, out int need);
			if (need <= 0 || need > 1 << 17) // the text can be 32 767 characters, plus its header
			{
				return "";
			}
			IntPtr buf = Marshal.AllocHGlobal(need);
			try
			{
				if (NtQueryInformationProcess(h, 60, buf, need, out _) != 0)
				{
					return "";
				}
				ushort length = (ushort)Marshal.ReadInt16(buf);
				IntPtr text = Marshal.ReadIntPtr(buf, IntPtr.Size);
				return text == IntPtr.Zero ? "" : Marshal.PtrToStringUni(text, length / 2) ?? "";
			}
			finally
			{
				Marshal.FreeHGlobal(buf);
			}
		}
		catch
		{
			return "";
		}
	}

	/// <summary>Whether the file carries a valid publisher signature. Checked offline: revocation lists are never fetched.</summary>
	private static bool IsSigned(string path)
	{
		IntPtr file = Marshal.StringToHGlobalUni(path);
		IntPtr fileInfo = IntPtr.Zero, data = IntPtr.Zero;
		try
		{
			var fi = new WinTrustFileInfo { Size = (uint)Marshal.SizeOf<WinTrustFileInfo>(), FilePath = file };
			fileInfo = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
			Marshal.StructureToPtr(fi, fileInfo, false);
			var wd = new WinTrustData
			{
				Size = (uint)Marshal.SizeOf<WinTrustData>(),
				UiChoice = 2, // none
				RevocationChecks = 0,
				UnionChoice = 1, // a file
				File = fileInfo,
				StateAction = 0,
				ProvFlags = 0x10 | 0x1000 // no revocation check, cache only: never online
			};
			data = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustData>());
			Marshal.StructureToPtr(wd, data, false);
			Guid action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
			// many of Windows' own files (and some drivers' tools) are signed in a Windows catalog instead of in the file
			return WinVerifyTrust(new IntPtr(-1), ref action, data) == 0 || GuardForensics.InCatalog(path);
		}
		catch
		{
			return false;
		}
		finally
		{
			Marshal.FreeHGlobal(file);
			if (fileInfo != IntPtr.Zero)
			{
				Marshal.FreeHGlobal(fileInfo);
			}
			if (data != IntPtr.Zero)
			{
				Marshal.FreeHGlobal(data);
			}
		}
	}

	/// <summary>Whether that process (the same one, not a new one given its id) still runs.</summary>
	private static bool Alive(uint pid, DateTime started)
	{
		IntPtr h = OpenProcess(0x1000, false, pid);
		if (h == IntPtr.Zero)
		{
			return false;
		}
		try
		{
			if (!GetExitCodeProcess(h, out uint code) || code != 259) // STILL_ACTIVE
			{
				return false;
			}
			// with no start time known it can't be told from a new process given its id: the sample decides instead
			return started != default && (GetProcessTimes(h, out long created, out _, out _, out _) && DateTime.FromFileTime(created) == started);
		}
		finally
		{
			CloseHandle(h);
		}
	}

	/// <summary>The process that owns the window in front.</summary>
	private static uint ForegroundPid()
	{
		IntPtr w = GetForegroundWindow();
		if (w == IntPtr.Zero)
		{
			return 0;
		}
		GetWindowThreadProcessId(w, out uint pid);
		return pid;
	}

	/// <summary>Seconds since the last key press or mouse move.</summary>
	private static double IdleSeconds()
	{
		var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
		return GetLastInputInfo(ref info) ? (Environment.TickCount - (int)info.Time) / 1000.0 : 0.0;
	}

	/// <summary>The processes that have a visible window with a title.</summary>
	private static HashSet<uint> WindowPids()
	{
		var pids = new HashSet<uint>();
		EnumWindows((IntPtr w, IntPtr _) =>
		{
			if (IsWindowVisible(w) && GetWindowTextLengthW(w) > 0)
			{
				GetWindowThreadProcessId(w, out uint pid);
				pids.Add(pid);
			}
			return true;
		}, IntPtr.Zero);
		return pids;
	}

	// ---- Windows ----

	[StructLayout(LayoutKind.Sequential)]
	private struct LastInputInfo
	{
		public uint Size, Time;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct WinTrustFileInfo
	{
		public uint Size;
		public IntPtr FilePath, File, KnownSubject;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct WinTrustData
	{
		public uint Size;
		public IntPtr PolicyCallbackData, SipClientData;
		public uint UiChoice, RevocationChecks, UnionChoice;
		public IntPtr File;
		public uint StateAction;
		public IntPtr StateData, UrlReference;
		public uint ProvFlags, UiContext;
		public IntPtr SignatureSettings;
	}

	private delegate bool EnumWindowsProc(IntPtr w, IntPtr l);

	[DllImport("user32.dll")]
	private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);

	[DllImport("user32.dll")]
	private static extern bool IsWindowVisible(IntPtr w);

	[DllImport("user32.dll")]
	private static extern int GetWindowTextLengthW(IntPtr w);

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(IntPtr w, out uint pid);

	[DllImport("user32.dll")]
	private static extern bool GetLastInputInfo(ref LastInputInfo info);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

	[DllImport("kernel32.dll")]
	private static extern bool TerminateProcess(IntPtr h, uint exitCode);

	[DllImport("user32.dll")]
	private static extern IntPtr GetForegroundWindow();

	[DllImport("kernel32.dll")]
	private static extern bool CloseHandle(IntPtr h);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
	private static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, StringBuilder name, ref int size);

	[DllImport("kernel32.dll")]
	private static extern bool GetProcessTimes(IntPtr h, out long created, out long exited, out long kernel, out long user);

	[DllImport("kernel32.dll")]
	private static extern bool GetExitCodeProcess(IntPtr h, out uint code);

	[DllImport("ntdll.dll")]
	private static extern int NtQueryInformationProcess(IntPtr h, int infoClass, IntPtr info, int length, out int returned);

	[DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
	private static extern int WinVerifyTrust(IntPtr window, ref Guid action, IntPtr data);
}
