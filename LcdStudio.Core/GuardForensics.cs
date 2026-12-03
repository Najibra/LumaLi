using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace LcdStudio.Core;

/// <summary>
/// What GPU Guard looks up about a program beyond its use of the card: what started it, where it connects, what makes
/// it start with Windows, and whether a Windows catalog vouches for its file. All of it is read from Windows itself,
/// offline; nothing is sent anywhere.
/// </summary>
internal static class GuardForensics
{
	/// <summary>Windows programs that run code for other programs: a miner hidden inside one runs under its name.</summary>
	internal static readonly HashSet<string> Hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
	{
		"rundll32", "regsvr32", "mshta", "wscript", "cscript", "powershell", "pwsh", "msbuild", "installutil", "regasm", "regsvcs", "cmstp"
	};

	/// <summary>Programs that run scripts: what a script starts, it starts on someone's say-so (cmd too, here).</summary>
	internal static readonly HashSet<string> ScriptParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
	{
		"powershell", "pwsh", "wscript", "cscript", "mshta", "cmd", "rundll32", "regsvr32"
	};

	/// <summary>
	/// Ports mining pools listen on (stratum), as a remote port of a live connection. Narrower than the command-line
	/// check: 5555 (a phone over ADB) and 7777 (many game servers) are left out, because a connection alone says less.
	/// </summary>
	internal static readonly HashSet<int> PoolPorts = new HashSet<int> { 3333, 4444, 14444, 14433, 10128, 10343, 20128, 45700 };

	/// <summary>Makers whose own programs are always signed: an unsigned file that names one is lying about itself.</summary>
	internal static readonly string[] Makers = { "Microsoft", "NVIDIA", "Advanced Micro Devices", "AMD", "Intel", "Google" };

	/// <summary>Windows processes that must never be paused or ended (the PC stops, or restarts).</summary>
	internal static readonly HashSet<string> Critical = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
	{
		"csrss", "wininit", "winlogon", "lsass", "smss", "services", "dwm", "System", "Registry", "svchost", "fontdrvhost", "lsaiso"
	};

	/// <summary>The maker a file's version info names, when it is one that always signs its programs ("" otherwise).</summary>
	internal static string ClaimedMaker(string company)
	{
		if (string.IsNullOrWhiteSpace(company))
		{
			return "";
		}
		string c = company.Trim();
		foreach (string m in Makers)
		{
			// the maker's name first and whole, the way they write it ("Intel Corporation", "NVIDIA Corporation"), so
			// "Intelligent Systems", "Amdocs" or "a Microsoft partner" don't count; "AMD" only in capitals
			var options = m == "AMD" ? System.Text.RegularExpressions.RegexOptions.None : System.Text.RegularExpressions.RegexOptions.IgnoreCase;
			if (System.Text.RegularExpressions.Regex.IsMatch(c, "^" + System.Text.RegularExpressions.Regex.Escape(m) + @"\b", options))
			{
				return m == "Advanced Micro Devices" ? "AMD" : m;
			}
		}
		return "";
	}

	// ---- the parent ----

	/// <summary>
	/// The process that started this one: its id, file and file name, or nulls when it has exited (a parent id Windows
	/// gave to a newer process is not the parent, so a parent that started after the child doesn't count).
	/// </summary>
	internal static (uint Pid, string Path, string Exe)? Parent(uint pid, DateTime childStarted)
	{
		uint ppid = 0;
		IntPtr h = OpenProcess(0x1000, false, pid);
		if (h == IntPtr.Zero)
		{
			return null;
		}
		try
		{
			int size = IntPtr.Size * 6;
			IntPtr buf = Marshal.AllocHGlobal(size);
			try
			{
				if (NtQueryInformationProcess(h, 0, buf, size, out _) != 0)
				{
					return null;
				}
				ppid = (uint)Marshal.ReadIntPtr(buf, IntPtr.Size * 5).ToInt64();
			}
			finally
			{
				Marshal.FreeHGlobal(buf);
			}
		}
		finally
		{
			CloseHandle(h);
		}
		if (ppid == 0 || ppid == 4)
		{
			return null;
		}
		IntPtr p = OpenProcess(0x1000, false, ppid);
		if (p == IntPtr.Zero)
		{
			return null;
		}
		try
		{
			if (!GetProcessTimes(p, out long created, out _, out _, out _) || (childStarted != default && DateTime.FromFileTime(created) > childStarted))
			{
				return null;
			}
			var sb = new StringBuilder(1024);
			int len = sb.Capacity;
			string path = QueryFullProcessImageNameW(p, 0, sb, ref len) ? sb.ToString() : "";
			return (ppid, path, path.Length > 0 ? System.IO.Path.GetFileNameWithoutExtension(path) : "");
		}
		finally
		{
			CloseHandle(p);
		}
	}

	// ---- connections ----

	/// <summary>
	/// Every TCP connection out of this PC that is open or opening, by owning process: the remote address and port. One
	/// call per sample (both IPv4 and IPv6); needs no administrator rights.
	/// </summary>
	internal static Dictionary<uint, List<(string Remote, int Port)>> Connections()
	{
		var byPid = new Dictionary<uint, List<(string, int)>>();
		Read(2, 24, (IntPtr row) =>
		{
			// MIB_TCPROW_OWNER_PID: state, local address, local port, remote address, remote port, owning pid
			uint state = (uint)Marshal.ReadInt32(row, 0);
			uint remote = (uint)Marshal.ReadInt32(row, 12);
			int port = Port(Marshal.ReadInt32(row, 16));
			uint pid = (uint)Marshal.ReadInt32(row, 20);
			if (Open(state) && remote != 0)
			{
				Add(byPid, pid, new System.Net.IPAddress(remote).ToString(), port);
			}
		});
		Read(23, 56, (IntPtr row) =>
		{
			// MIB_TCP6ROW_OWNER_PID: local address (16), scope, port, remote address (16), scope, port, state, pid
			var addr = new byte[16];
			Marshal.Copy(row + 24, addr, 0, 16);
			int port = Port(Marshal.ReadInt32(row, 44));
			uint state = (uint)Marshal.ReadInt32(row, 48);
			uint pid = (uint)Marshal.ReadInt32(row, 52);
			if (Open(state) && addr.Any((byte b) => b != 0))
			{
				Add(byPid, pid, "[" + new System.Net.IPAddress(addr).ToString() + "]", port);
			}
		});
		return byPid;
	}

	private static bool Open(uint state) => state == 5 || state == 3; // established, or SYN sent

	private static int Port(int raw) => ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);

	private static void Add(Dictionary<uint, List<(string, int)>> byPid, uint pid, string remote, int port)
	{
		if (!byPid.TryGetValue(pid, out var list))
		{
			byPid[pid] = list = new List<(string, int)>();
		}
		if (list.Count < 32)
		{
			list.Add((remote, port));
		}
	}

	private static void Read(int family, int rowSize, Action<IntPtr> row)
	{
		int size = 0;
		// TCP_TABLE_OWNER_PID_ALL; the table can grow between the two calls, so ask again a couple of times
		for (int attempt = 0; attempt < 3; attempt++)
		{
			GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, 5, 0);
			if (size <= 0 || size > 16 << 20)
			{
				return;
			}
			size += 4096;
			IntPtr buf = Marshal.AllocHGlobal(size);
			try
			{
				uint r = GetExtendedTcpTable(buf, ref size, false, family, 5, 0);
				if (r == 122) // ERROR_INSUFFICIENT_BUFFER
				{
					continue;
				}
				if (r != 0)
				{
					return;
				}
				int count = Marshal.ReadInt32(buf);
				for (int i = 0; i < count && 4 + (long)(i + 1) * rowSize <= size; i++)
				{
					row(buf + 4 + i * rowSize);
				}
				return;
			}
			finally
			{
				Marshal.FreeHGlobal(buf);
			}
		}
	}

	/// <summary>The first connection to a port mining pools use, as "address:port", or "".</summary>
	internal static string PoolConnection(List<(string Remote, int Port)>? connections)
	{
		if (connections == null)
		{
			return "";
		}
		foreach (var (remote, port) in connections)
		{
			if (PoolPorts.Contains(port) && Public(remote))
			{
				return remote + ":" + port;
			}
		}
		return "";
	}

	/// <summary>An address on the internet, not this PC or the home network (a pool is out there; a LAN box is yours).</summary>
	internal static bool Public(string remote)
	{
		if (!System.Net.IPAddress.TryParse(remote.Trim('[', ']'), out System.Net.IPAddress? ip))
		{
			return false;
		}
		if (System.Net.IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal)
		{
			return false;
		}
		if (ip.IsIPv4MappedToIPv6)
		{
			ip = ip.MapToIPv4();
		}
		byte[] b = ip.GetAddressBytes();
		if (b.Length == 4)
		{
			return !(b[0] == 10 || b[0] == 127 || b[0] == 172 && b[1] >= 16 && b[1] <= 31 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254 || b[0] == 100 && b[1] >= 64 && b[1] <= 127 || b[0] == 0);
		}
		return true;
	}

	// ---- starting with Windows ----

	private static readonly ConcurrentDictionary<string, (DateTime At, List<string> Found)> StartupCache = new ConcurrentDictionary<string, (DateTime, List<string>)>(StringComparer.OrdinalIgnoreCase);

	private static readonly ConcurrentDictionary<string, byte> StartupPending = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// What makes the program start with Windows, when known: looked up on the thread pool (it reads the registry, the
	/// Startup folders and the scheduled tasks, which takes a moment), so the first call returns null and starts it.
	/// Kept for ten minutes.
	/// </summary>
	internal static List<string>? StartupLater(string path)
	{
		if (path.Length == 0)
		{
			return new List<string>();
		}
		if (StartupCache.TryGetValue(path, out var known) && (DateTime.UtcNow - known.At).TotalMinutes < 10.0)
		{
			return known.Found;
		}
		if (StartupPending.TryAdd(path, 0))
		{
			System.Threading.Tasks.Task.Run(() =>
			{
				try
				{
					StartupCache[path] = (DateTime.UtcNow, Startup(path));
				}
				catch
				{
					StartupCache[path] = (DateTime.UtcNow, new List<string>());
				}
				finally
				{
					StartupPending.TryRemove(path, out _);
				}
			});
		}
		return known.Found;
	}

	/// <summary>Every place that starts this program file with Windows, in words ("scheduled task \Updater").</summary>
	internal static List<string> Startup(string path)
	{
		var found = new List<string>();
		string file = System.IO.Path.GetFileName(path);
		bool Names(string? value) => !string.IsNullOrEmpty(value) && Environment.ExpandEnvironmentVariables(value).Contains(path, StringComparison.OrdinalIgnoreCase);
		// the Run keys, for this user and for everyone (and 32-bit programs' own)
		foreach (var (root, rootName) in new[] { (Microsoft.Win32.Registry.CurrentUser, "HKCU"), (Microsoft.Win32.Registry.LocalMachine, "HKLM") })
		{
			foreach (string key in new[] { "Software\\Microsoft\\Windows\\CurrentVersion\\Run", "Software\\Microsoft\\Windows\\CurrentVersion\\RunOnce", "Software\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Run", "Software\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\RunOnce" })
			{
				try
				{
					using var k = root.OpenSubKey(key);
					if (k == null)
					{
						continue;
					}
					foreach (string name in k.GetValueNames())
					{
						if (Names(k.GetValue(name) as string))
						{
							found.Add($"the {(key.EndsWith("Once") ? "RunOnce" : "Run")} list in the registry ({rootName}, \"{name}\")");
						}
					}
				}
				catch
				{
				}
			}
		}
		// Winlogon's shell and user-init: Windows runs whatever they name at every sign-in
		try
		{
			using var w = Microsoft.Win32.Registry.LocalMachine.OpenSubKey("Software\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon");
			foreach (string v in new[] { "Shell", "Userinit" })
			{
				if (Names(w?.GetValue(v) as string))
				{
					found.Add($"Winlogon's {v} setting in the registry");
				}
			}
		}
		catch
		{
		}
		// services
		try
		{
			using var services = Microsoft.Win32.Registry.LocalMachine.OpenSubKey("SYSTEM\\CurrentControlSet\\Services");
			foreach (string name in services?.GetSubKeyNames() ?? Array.Empty<string>())
			{
				try
				{
					using var s = services!.OpenSubKey(name);
					if (Names(s?.GetValue("ImagePath", null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) as string))
					{
						found.Add($"the Windows service \"{name}\"");
					}
				}
				catch
				{
				}
			}
		}
		catch
		{
		}
		// the Startup folders: the program itself, or a shortcut that names it
		foreach (Environment.SpecialFolder folder in new[] { Environment.SpecialFolder.Startup, Environment.SpecialFolder.CommonStartup })
		{
			try
			{
				string dir = Environment.GetFolderPath(folder);
				if (dir.Length == 0 || !Directory.Exists(dir))
				{
					continue;
				}
				foreach (string f in Directory.EnumerateFiles(dir))
				{
					if (string.Equals(f, path, StringComparison.OrdinalIgnoreCase) || f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && FileNames(f, path))
					{
						found.Add($"the Startup folder ({System.IO.Path.GetFileName(f)})");
					}
				}
			}
			catch
			{
			}
		}
		// scheduled tasks: each is an XML file under System32\Tasks (only an administrator can read most of them)
		try
		{
			string tasks = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "Tasks");
			int seen = 0;
			var pending = new Stack<string>();
			pending.Push(tasks);
			while (pending.Count > 0 && seen < 5000)
			{
				string dir = pending.Pop();
				try
				{
					foreach (string d in Directory.EnumerateDirectories(dir))
					{
						pending.Push(d);
					}
					foreach (string f in Directory.EnumerateFiles(dir))
					{
						if (++seen > 5000)
						{
							break;
						}
						if (FileNames(f, path))
						{
							found.Add($"the scheduled task \"{f[tasks.Length..]}\"");
						}
					}
				}
				catch
				{
				}
			}
		}
		catch
		{
		}
		return found.Distinct().ToList();
	}

	/// <summary>Whether a small file (a shortcut, a task's XML) names the program's path, in UTF-16 or in ANSI.</summary>
	private static bool FileNames(string file, string path)
	{
		try
		{
			var fi = new FileInfo(file);
			if (fi.Length > 256 * 1024)
			{
				return false;
			}
			byte[] bytes = File.ReadAllBytes(file);
			string wide = Encoding.Unicode.GetString(bytes);
			if (wide.Contains(path, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
			return Encoding.Latin1.GetString(bytes).Contains(path, StringComparison.OrdinalIgnoreCase)
				|| Encoding.UTF8.GetString(bytes).Contains(path, StringComparison.OrdinalIgnoreCase);
		}
		catch
		{
			return false;
		}
	}

	// ---- catalog signatures ----

	/// <summary>
	/// Whether a Windows catalog (the signed lists Windows keeps of its own files and drivers) lists this exact file.
	/// Many of Windows' own programs carry no signature in the file and are signed this way instead. Only an
	/// administrator can add a catalog, so a listed file is as vouched for as a signed one.
	/// </summary>
	internal static bool InCatalog(string path)
	{
		IntPtr admin = IntPtr.Zero;
		try
		{
			if (!CryptCATAdminAcquireContext2(out admin, IntPtr.Zero, "SHA256", IntPtr.Zero, 0))
			{
				return false;
			}
			using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			IntPtr file = fs.SafeFileHandle.DangerousGetHandle();
			int size = 0;
			CryptCATAdminCalcHashFromFileHandle2(admin, file, ref size, null, 0);
			if (size <= 0 || size > 256)
			{
				return false;
			}
			var hash = new byte[size];
			if (!CryptCATAdminCalcHashFromFileHandle2(admin, file, ref size, hash, 0))
			{
				return false;
			}
			IntPtr previous = IntPtr.Zero;
			IntPtr info = CryptCATAdminEnumCatalogFromHash(admin, hash, size, 0, ref previous);
			if (info == IntPtr.Zero)
			{
				return false;
			}
			CryptCATAdminReleaseCatalogContext(admin, info, 0);
			return true;
		}
		catch
		{
			return false;
		}
		finally
		{
			if (admin != IntPtr.Zero)
			{
				CryptCATAdminReleaseContext(admin, 0);
			}
		}
	}

	// ---- pausing ----

	/// <summary>
	/// Pauses (or resumes) the flagged process, only if it is still the very process that was flagged. A paused process
	/// keeps its memory but does no work until resumed or ended. Returns an error, or null.
	/// </summary>
	internal static string? Pause(GuardFinding f, bool pause)
	{
		var key = (f.Pid, f.FirstSeenStart);
		// LumaLi pauses a process once: a second Pause is nothing, and Resume undoes exactly what LumaLi did
		if (pause && PausedByUs.ContainsKey(key) || !pause && !PausedByUs.ContainsKey(key))
		{
			f.Paused = pause;
			return null;
		}
		if (f.FirstSeenStart == default)
		{
			return "Windows doesn't let LumaLi look into this process, so it can't be sure it is still the same one.";
		}
		if (Critical.Contains(f.Exe) && f.InWindows)
		{
			return $"{f.Exe} is part of Windows itself: pausing it would stop the PC.";
		}
		IntPtr h = OpenProcess(0x0800 | 0x1000, false, f.Pid); // PROCESS_SUSPEND_RESUME | PROCESS_QUERY_LIMITED_INFORMATION
		if (h == IntPtr.Zero)
		{
			int err = Marshal.GetLastWin32Error();
			return err == 87 ? "It has already exited." : "Windows didn't let LumaLi pause it. Run LumaLi as administrator.";
		}
		try
		{
			if (!GetProcessTimes(h, out long created, out _, out _, out _) || DateTime.FromFileTime(created) != f.FirstSeenStart)
			{
				return "It has already exited (another program now has its process id, and was left alone).";
			}
			int r = pause ? NtSuspendProcess(h) : NtResumeProcess(h);
			if (r != 0)
			{
				return $"Windows didn't let LumaLi {(pause ? "pause" : "resume")} it (0x{r:X8}). Run LumaLi as administrator.";
			}
			if (pause)
			{
				PausedByUs[key] = DateTime.Now;
			}
			else
			{
				PausedByUs.TryRemove(key, out _);
				ResumedAt[key] = DateTime.Now;
			}
			f.Paused = pause;
			return null;
		}
		finally
		{
			CloseHandle(h);
		}
	}

	/// <summary>The processes LumaLi paused (by id and start time), so it can always resume them, finding or not.</summary>
	private static readonly ConcurrentDictionary<(uint Pid, DateTime Started), DateTime> PausedByUs = new ConcurrentDictionary<(uint, DateTime), DateTime>();

	/// <summary>When LumaLi paused it (DateTime.MinValue when it didn't).</summary>
	internal static DateTime PausedAt(uint pid, DateTime started) => PausedByUs.TryGetValue((pid, started), out DateTime at) ? at : DateTime.MinValue;

	/// <summary>
	/// Something else resumed a process LumaLi paused (a watchdog, a process tool): LumaLi no longer counts it as paused,
	/// so its card offers Pause again and its behaviour counts again.
	/// </summary>
	internal static void ResumedElsewhere(uint pid, DateTime started)
	{
		if (PausedByUs.TryRemove((pid, started), out _))
		{
			ResumedAt[(pid, started)] = DateTime.Now;
			Log.Write($"gpu guard: process {pid}, paused by LumaLi, was resumed by something else");
		}
	}

	/// <summary>When LumaLi resumed each process it had paused.</summary>
	private static readonly ConcurrentDictionary<(uint Pid, DateTime Started), DateTime> ResumedAt = new ConcurrentDictionary<(uint, DateTime), DateTime>();

	internal static bool IsPaused(uint pid, DateTime started) => PausedByUs.ContainsKey((pid, started));

	/// <summary>
	/// Whether LumaLi itself made the process quiet: paused now, or resumed in the last 20 seconds (the counters average
	/// over the samples). Its going quiet or coming back then says nothing about it.
	/// </summary>
	internal static bool QuietedByUs(uint pid, DateTime started, DateTime now) =>
		PausedByUs.ContainsKey((pid, started)) || ResumedAt.TryGetValue((pid, started), out DateTime at) && (now - at).TotalSeconds < 20.0;

	/// <summary>Resumes every process LumaLi paused that still runs (GPU Guard off, LumaLi closing). Returns how many.</summary>
	internal static int ResumeAll()
	{
		int n = 0;
		foreach (var key in PausedByUs.Keys.ToList())
		{
			if (Resume(key.Pid, key.Started))
			{
				n++;
			}
			PausedByUs.TryRemove(key, out _);
			ResumedAt[key] = DateTime.Now;
		}
		return n;
	}

	/// <summary>Forgets a paused process that has gone.</summary>
	internal static void Forget(uint pid, DateTime started)
	{
		PausedByUs.TryRemove((pid, started), out _);
		ResumedAt.TryRemove((pid, started), out _);
	}

	private static bool Resume(uint pid, DateTime started)
	{
		IntPtr h = OpenProcess(0x0800 | 0x1000, false, pid);
		if (h == IntPtr.Zero)
		{
			return false;
		}
		try
		{
			return GetProcessTimes(h, out long created, out _, out _, out _) && DateTime.FromFileTime(created) == started && NtResumeProcess(h) == 0;
		}
		finally
		{
			CloseHandle(h);
		}
	}

	// ---- evidence ----

	/// <summary>
	/// Everything LumaLi knows about a finding, written to a text file in LumaLi's folder (evidence\), for an antivirus
	/// vendor, a forum or a technician. Returns the file's path. Reads the file (its fingerprint, version info), so call
	/// it off the window's thread.
	/// </summary>
	internal static string SaveEvidence(GuardFinding f)
	{
		var sb = new StringBuilder();
		sb.AppendLine("LumaLi GPU Guard evidence");
		sb.AppendLine($"written {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
		sb.AppendLine();
		sb.AppendLine($"program:       {f.Name} ({f.Exe})");
		sb.AppendLine($"level:         {f.Level}, score {f.Score}");
		sb.AppendLine($"process:       {f.Pid}, started {(f.FirstSeenStart == default ? "unknown" : f.FirstSeenStart.ToString("yyyy-MM-dd HH:mm:ss"))}, {(f.Running ? f.Paused ? "paused by LumaLi" : "running" : "not running")}");
		sb.AppendLine($"first seen:    {f.FirstSeen:yyyy-MM-dd HH:mm:ss}{(f.DuringGame.Length > 0 ? " while playing " + f.DuringGame : "")}");
		sb.AppendLine($"last seen:     {f.LastSeen:yyyy-MM-dd HH:mm:ss}");
		sb.AppendLine($"peak use:      {f.PeakGpu:0}% of the GPU, {f.PeakVram:0.00} GB of graphics memory");
		sb.AppendLine();
		sb.AppendLine("why:");
		foreach (string r in f.Reasons)
		{
			sb.AppendLine("  - " + r);
		}
		sb.AppendLine();
		sb.AppendLine($"file:          {(f.Path.Length > 0 ? f.Path : "(Windows wouldn't say)")}");
		if (f.Path.Length > 0 && File.Exists(f.Path))
		{
			try
			{
				var fi = new FileInfo(f.Path);
				sb.AppendLine($"size:          {fi.Length:N0} bytes");
				sb.AppendLine($"created:       {fi.CreationTime:yyyy-MM-dd HH:mm:ss}");
				sb.AppendLine($"modified:      {fi.LastWriteTime:yyyy-MM-dd HH:mm:ss}");
			}
			catch
			{
			}
			sb.AppendLine($"SHA-256:       {GpuGuard.Hash(f.Path) ?? "(couldn't read the file)"}");
			try
			{
				FileVersionInfo v = FileVersionInfo.GetVersionInfo(f.Path);
				sb.AppendLine($"company:       {v.CompanyName}");
				sb.AppendLine($"product:       {v.ProductName} {v.ProductVersion}");
				sb.AppendLine($"description:   {v.FileDescription}");
				sb.AppendLine($"original name: {v.OriginalFilename}");
			}
			catch
			{
			}
		}
		sb.AppendLine($"command line:  {(f.CommandLine.Length > 0 ? f.CommandLine : "(Windows wouldn't say)")}");
		sb.AppendLine($"started by:    {(f.Parent.Length > 0 ? f.Parent : "(unknown, or it has exited)")}");
		List<(string Remote, int Port)> now = new List<(string, int)>();
		try
		{
			if (f.Running && Connections().TryGetValue(f.Pid, out var c))
			{
				now = c;
			}
		}
		catch
		{
		}
		sb.AppendLine("connections:");
		foreach (string c in f.Connections.Concat(now.Select(((string Remote, int Port) x) => $"{x.Remote}:{x.Port}")).Distinct())
		{
			sb.AppendLine("  - " + c + (PoolPorts.Contains(PortOf(c)) ? "   (a port mining pools use)" : ""));
		}
		if (f.Connections.Count == 0 && now.Count == 0)
		{
			sb.AppendLine("  (none seen)");
		}
		sb.AppendLine("starts with Windows through:");
		List<string> startup = f.Path.Length > 0 ? Startup(f.Path) : new List<string>();
		foreach (string s in startup)
		{
			sb.AppendLine("  - " + s);
		}
		if (startup.Count == 0)
		{
			sb.AppendLine("  (nothing found; scheduled tasks can only be read when LumaLi runs as administrator)");
		}
		sb.AppendLine();
		sb.AppendLine("What to do: scan the PC with Windows Security (Full scan, then Microsoft Defender Offline scan), and remove");
		sb.AppendLine("what starts it with Windows (above). Upload the file at virustotal.com to see what antivirus programs think.");
		string dir = System.IO.Path.Combine(Store.Folder, "evidence");
		Directory.CreateDirectory(dir);
		string safe = string.Concat(f.Exe.Select((char ch) => System.IO.Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
		string file = System.IO.Path.Combine(dir, $"{(safe.Length > 0 ? safe : "program")}-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
		File.WriteAllText(file, sb.ToString());
		return file;
	}

	private static int PortOf(string endpoint)
	{
		int i = endpoint.LastIndexOf(':');
		return i >= 0 && int.TryParse(endpoint[(i + 1)..], out int p) ? p : 0;
	}

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

	[DllImport("kernel32.dll")]
	private static extern bool CloseHandle(IntPtr h);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
	private static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, StringBuilder name, ref int size);

	[DllImport("kernel32.dll")]
	private static extern bool GetProcessTimes(IntPtr h, out long created, out long exited, out long kernel, out long user);

	[DllImport("ntdll.dll")]
	private static extern int NtQueryInformationProcess(IntPtr h, int infoClass, IntPtr info, int length, out int returned);

	[DllImport("ntdll.dll")]
	private static extern int NtSuspendProcess(IntPtr h);

	[DllImport("ntdll.dll")]
	private static extern int NtResumeProcess(IntPtr h);

	[DllImport("iphlpapi.dll")]
	private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);

	[DllImport("wintrust.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern bool CryptCATAdminAcquireContext2(out IntPtr admin, IntPtr subsystem, string hashAlgorithm, IntPtr policy, uint flags);

	[DllImport("wintrust.dll", SetLastError = true)]
	private static extern bool CryptCATAdminCalcHashFromFileHandle2(IntPtr admin, IntPtr file, ref int size, byte[]? hash, uint flags);

	[DllImport("wintrust.dll", SetLastError = true)]
	private static extern IntPtr CryptCATAdminEnumCatalogFromHash(IntPtr admin, byte[] hash, int size, uint flags, ref IntPtr previous);

	[DllImport("wintrust.dll")]
	private static extern bool CryptCATAdminReleaseCatalogContext(IntPtr admin, IntPtr info, uint flags);

	[DllImport("wintrust.dll")]
	private static extern bool CryptCATAdminReleaseContext(IntPtr admin, uint flags);
}
