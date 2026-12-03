using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;

namespace LcdStudio.Core;

/// <summary>One app on the graphics card: its share of the GPU, what it uses it for, and the memory it holds.</summary>
public sealed class GpuApp
{
	public string Name { get; init; } = "";

	/// <summary>Its share of the GPU (%), counted like Task Manager: the busiest engine type's total.</summary>
	public float Gpu { get; init; }

	public float ThreeD { get; init; }

	public float Compute { get; init; }

	public float Encode { get; init; }

	public float Decode { get; init; }

	/// <summary>Graphics memory it holds on the card (GB).</summary>
	public float Vram { get; init; }

	/// <summary>System memory it has the card reach into (GB).</summary>
	public float Shared { get; init; }

	/// <summary>The game in front (the app whose frame rate is shown).</summary>
	public bool IsGame { get; init; }

	/// <summary>What it is doing on the GPU, for a tag: GAME, REC (encoding video), VIDEO (decoding), AI (compute), or "".</summary>
	public string Tag => IsGame ? "GAME" : Encode >= 2f ? "REC" : Compute >= 5f && Compute >= ThreeD ? "AI" : Decode >= 2f ? "VIDEO" : "";
}

/// <summary>One process on the graphics card, before apps are added up by name (for GPU Guard).</summary>
public sealed class GpuProc
{
	public uint Pid { get; init; }

	/// <summary>The program's file name without ".exe" ("xmrig").</summary>
	public string Exe { get; init; } = "";

	/// <summary>The app name it is shown under (its description, or the file name).</summary>
	public string Name { get; init; } = "";

	public float Gpu { get; init; }

	public float ThreeD { get; init; }

	public float Compute { get; init; }

	public float Vram { get; init; }

	public bool IsGame { get; init; }

	/// <summary>When the process started (default when Windows won't say): with the id, it names one process for sure.</summary>
	public DateTime Started { get; init; }
}

/// <summary>The apps on the graphics card at one moment, busiest first.</summary>
public sealed class GpuAppsSnapshot
{
	public List<GpuApp> Apps { get; init; } = new List<GpuApp>();

	/// <summary>Every process using the card, one by one.</summary>
	public List<GpuProc> Procs { get; init; } = new List<GpuProc>();

	/// <summary>Graphics memory in use on the card by every app together (GB).</summary>
	public float VramUsed { get; init; }

	public DateTime At { get; init; } = DateTime.UtcNow;

	public GpuApp? Game => Apps.FirstOrDefault((GpuApp a) => a.IsGame);

	/// <summary>Everything but the game.</summary>
	public IEnumerable<GpuApp> Background => Apps.Where((GpuApp a) => !a.IsGame);
}

/// <summary>
/// Which apps use the graphics card, from Windows' own GPU counters (the ones Task Manager's GPU columns read):
/// "GPU Engine" utilisation per process and engine, and "GPU Process Memory" per process. No administrator rights,
/// no driver, any vendor. Only the main card counts (the one holding the most graphics memory), so an integrated GPU
/// driving the desktop doesn't mix in. Apps with several processes (browsers, Discord) are added up under one name.
/// Reading the engine counters costs a few milliseconds when hundreds of processes have GPU contexts, so a sample is
/// taken every 2 s, and only while something on a screen shows these readings (see <see cref="Sensors"/>).
/// </summary>
public sealed class GpuApps : IDisposable
{
	private IntPtr _query, _engine, _memory, _shared, _adapter;

	private bool _opened, _failed, _primed;

	private readonly Dictionary<uint, (string Name, DateTime Seen)> _names = new Dictionary<uint, (string, DateTime)>();

	/// <summary>The time the last sample took (ms), to back off on a PC where the counters are slow.</summary>
	public double LastCostMs { get; private set; }

	/// <summary>Why there is no reading, for the device report ("" when sampling works).</summary>
	public string Problem { get; private set; } = "";

	/// <summary>A made-up snapshot for previews (--demo-gpu); sampling leaves it alone while set.</summary>
	public static GpuAppsSnapshot? Demo { get; set; }

	private bool Open()
	{
		if (_opened)
		{
			return !_failed;
		}
		_opened = true;
		try
		{
			int err = PdhOpenQueryW(null, IntPtr.Zero, out _query);
			if (err != 0)
			{
				return Fail($"no counter query ({err:X})");
			}
			err = PdhAddEnglishCounterW(_query, "\\GPU Engine(*)\\Utilization Percentage", IntPtr.Zero, out _engine);
			if (err != 0)
			{
				return Fail($"Windows has no GPU engine counters ({err:X}); they need Windows 10 1709 or later and a WDDM 2 driver");
			}
			PdhAddEnglishCounterW(_query, "\\GPU Process Memory(*)\\Dedicated Usage", IntPtr.Zero, out _memory);
			PdhAddEnglishCounterW(_query, "\\GPU Process Memory(*)\\Shared Usage", IntPtr.Zero, out _shared);
			PdhAddEnglishCounterW(_query, "\\GPU Adapter Memory(*)\\Dedicated Usage", IntPtr.Zero, out _adapter);
			return true;
		}
		catch (Exception ex)
		{
			return Fail(ex.Message);
		}
	}

	private bool Fail(string why)
	{
		_failed = true;
		Problem = why;
		Log.Write("gpu apps: " + why);
		return false;
	}

	/// <summary>Takes a sample. The first one only primes the rate counters and returns null.</summary>
	public GpuAppsSnapshot? Sample(uint gamePid)
	{
		if (!Open())
		{
			return null;
		}
		var sw = Stopwatch.StartNew();
		if (PdhCollectQueryData(_query) != 0)
		{
			return null;
		}
		if (!_primed)
		{
			_primed = true;
			return null;
		}
		// the main card: the adapter holding the most graphics memory
		string? luid = null;
		double best = -1.0;
		float adapterUsed = 0f;
		foreach (var (name, value) in Read(_adapter, large: true))
		{
			if (value > best)
			{
				best = value;
				luid = Luid(name);
				adapterUsed = (float)(value / 1073741824.0);
			}
		}
		var engines = new Dictionary<uint, Dictionary<string, double>>();
		foreach (var (name, value) in Read(_engine, large: false))
		{
			uint pid = Pid(name);
			if (pid == 0 || (luid != null && Luid(name) != luid))
			{
				continue;
			}
			int at = name.LastIndexOf("engtype_", StringComparison.Ordinal);
			string type = at < 0 ? "3D" : name.Substring(at + 8);
			if (!engines.TryGetValue(pid, out var byType))
			{
				engines[pid] = byType = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
			}
			byType.TryGetValue(type, out double sum);
			byType[type] = sum + value;
		}
		var vram = new Dictionary<uint, double>();
		var shared = new Dictionary<uint, double>();
		foreach (var (counter, into) in new[] { (_memory, vram), (_shared, shared) })
		{
			foreach (var (name, value) in Read(counter, large: true))
			{
				uint pid = Pid(name);
				if (pid != 0 && (luid == null || Luid(name) == luid))
				{
					into.TryGetValue(pid, out double sum);
					into[pid] = sum + value;
				}
			}
		}

		// add up by app name; the game is kept apart by its process
		var procs = new List<GpuProc>();
		var present = new HashSet<uint>();
		var groups = new Dictionary<string, (double D3, double Comp, double Enc, double Dec, double Other, double Vram, double Shared, bool Game)>(StringComparer.OrdinalIgnoreCase);
		DateTime now = DateTime.UtcNow;
		foreach (uint pid in engines.Keys.Concat(vram.Keys).Distinct())
		{
			engines.TryGetValue(pid, out var byType);
			vram.TryGetValue(pid, out double v);
			shared.TryGetValue(pid, out double s);
			double d3 = 0, comp = 0, enc = 0, dec = 0, other = 0;
			if (byType != null)
			{
				foreach (var (type, u) in byType)
				{
					if (type.Equals("3D", StringComparison.OrdinalIgnoreCase) || type.StartsWith("Graphics", StringComparison.OrdinalIgnoreCase))
					{
						d3 += u;
					}
					else if (type.StartsWith("Compute", StringComparison.OrdinalIgnoreCase) || type.Equals("Cuda", StringComparison.OrdinalIgnoreCase))
					{
						comp += u;
					}
					else if (type.Equals("VideoEncode", StringComparison.OrdinalIgnoreCase))
					{
						enc += u;
					}
					else if (type.StartsWith("Video", StringComparison.OrdinalIgnoreCase))
					{
						dec += u;
					}
					else
					{
						other = Math.Max(other, u); // copy, security and the rest
					}
				}
			}
			if (d3 + comp + enc + dec + other < 0.05 && v < 16.0 * 1048576.0)
			{
				continue; // idle with a few MB: every app with a window has a context
			}
			bool game = pid == gamePid && gamePid != 0;
			// a new process given a gone one's id must not inherit its name
			DateTime started = StartTime(pid);
			if (_started.TryGetValue(pid, out DateTime before) && before != started)
			{
				_names.Remove(pid);
				_exes.Remove(pid);
			}
			_started[pid] = started;
			present.Add(pid);
			string name = Name(pid, now);
			if (name.Length == 0)
			{
				continue;
			}
			procs.Add(new GpuProc
			{
				Pid = pid,
				Exe = Exe(pid),
				Name = name,
				Gpu = (float)Math.Min(100.0, Math.Max(Math.Max(d3, comp), Math.Max(Math.Max(enc, dec), other))),
				ThreeD = (float)Math.Min(100.0, d3),
				Compute = (float)Math.Min(100.0, comp),
				Vram = (float)(v / 1073741824.0),
				IsGame = game,
				Started = started
			});
			string key = game ? "\u0001" + name : name;
			groups.TryGetValue(key, out var g);
			groups[key] = (g.D3 + d3, g.Comp + comp, g.Enc + enc, g.Dec + dec, Math.Max(g.Other, other), g.Vram + v, g.Shared + s, game);
		}
		// forget processes that have gone (or gone quiet): their ids can be given to new processes
		foreach (uint gone in _started.Keys.Where((uint pid) => !present.Contains(pid)).ToList())
		{
			_started.Remove(gone);
			_names.Remove(gone);
			_exes.Remove(gone);
		}
		var apps = new List<GpuApp>();
		foreach (var (key, g) in groups)
		{
			float busiest = (float)Math.Min(100.0, Math.Max(Math.Max(g.D3, g.Comp), Math.Max(Math.Max(g.Enc, g.Dec), g.Other)));
			apps.Add(new GpuApp
			{
				Name = key.TrimStart('\u0001'),
				Gpu = busiest,
				ThreeD = (float)Math.Min(100.0, g.D3),
				Compute = (float)Math.Min(100.0, g.Comp),
				Encode = (float)Math.Min(100.0, g.Enc),
				Decode = (float)Math.Min(100.0, g.Dec),
				Vram = (float)(g.Vram / 1073741824.0),
				Shared = (float)(g.Shared / 1073741824.0),
				IsGame = g.Game
			});
		}
		// the game first while it runs, then by GPU share, then by memory held
		apps.Sort((GpuApp a, GpuApp b) => a.IsGame != b.IsGame ? (a.IsGame ? -1 : 1) : Math.Abs(a.Gpu - b.Gpu) >= 0.5f ? b.Gpu.CompareTo(a.Gpu) : b.Vram.CompareTo(a.Vram));
		LastCostMs = sw.Elapsed.TotalMilliseconds;
		return new GpuAppsSnapshot { Apps = apps, Procs = procs, VramUsed = adapterUsed > 0f ? adapterUsed : apps.Sum((GpuApp a) => a.Vram), At = now };
	}

	private readonly Dictionary<uint, string> _exes = new Dictionary<uint, string>();

	private readonly Dictionary<uint, DateTime> _started = new Dictionary<uint, DateTime>();

	/// <summary>When a process started (default when Windows won't say).</summary>
	internal static DateTime StartTime(uint pid)
	{
		IntPtr h = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
		if (h == IntPtr.Zero)
		{
			return default;
		}
		try
		{
			return GetProcessTimes(h, out long created, out _, out _, out _) ? DateTime.FromFileTime(created) : default;
		}
		finally
		{
			CloseHandle(h);
		}
	}

	[DllImport("kernel32.dll")]
	private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

	[DllImport("kernel32.dll")]
	private static extern bool CloseHandle(IntPtr h);

	[DllImport("kernel32.dll")]
	private static extern bool GetProcessTimes(IntPtr h, out long created, out long exited, out long kernel, out long user);

	/// <summary>The program's file name, as Windows has it ("xmrig").</summary>
	private string Exe(uint pid)
	{
		if (_exes.TryGetValue(pid, out string? exe))
		{
			return exe;
		}
		exe = "";
		try
		{
			using Process p = Process.GetProcessById((int)pid);
			exe = p.ProcessName;
		}
		catch
		{
		}
		if (_exes.Count > 2000)
		{
			_exes.Clear();
		}
		return _exes[pid] = exe;
	}

	/// <summary>An app's friendly name: the program's description ("Google Chrome", "Cyberpunk 2077"), else its file name.</summary>
	private string Name(uint pid, DateTime now)
	{
		if (_names.TryGetValue(pid, out var known))
		{
			_names[pid] = (known.Name, now);
			return known.Name;
		}
		string name = "";
		try
		{
			using Process p = Process.GetProcessById((int)pid);
			name = p.ProcessName;
			if (name is "dwm" or "csrss" or "Idle" or "System")
			{
				// a fake "csrss" outside Windows is still listed, so GPU Guard can see it
				name = name == "dwm" ? "Windows desktop" : name == "csrss" ? "Windows (csrss)" : "";
			}
			else
			{
				try
				{
					string? desc = p.MainModule?.FileVersionInfo.FileDescription?.Trim();
					if (!string.IsNullOrEmpty(desc) && desc.Length <= 32 && !desc.Contains(".exe", StringComparison.OrdinalIgnoreCase) && !desc.Contains("Launcher", StringComparison.OrdinalIgnoreCase))
					{
						name = desc;
					}
				}
				catch
				{
					// another user's or an elevated process: its file name will do
				}
				name = Pretty(name);
			}
		}
		catch
		{
		}
		_names[pid] = (name, now);
		return name;
	}

	internal static string Pretty(string name)
	{
		name = name.Replace("-Win64-Shipping", "").Replace("_", " ").Trim();
		if (name.EndsWith(" Helper", StringComparison.Ordinal) || name.EndsWith(" (GPU)", StringComparison.Ordinal))
		{
			name = name[..name.LastIndexOf(' ')];
		}
		return name.Length > 26 ? name[..26] : name;
	}

	/// <summary>The process id in an instance name such as "pid_1234_luid_0x00000000_0x0000D1B5_phys_0_eng_0_engtype_3D".</summary>
	private static uint Pid(string instance)
	{
		if (!instance.StartsWith("pid_", StringComparison.Ordinal))
		{
			return 0;
		}
		int end = instance.IndexOf('_', 4);
		return uint.TryParse(end < 0 ? instance[4..] : instance[4..end], NumberStyles.None, CultureInfo.InvariantCulture, out uint pid) ? pid : 0;
	}

	/// <summary>The adapter's "0x00000000_0x0000D1B5" in an instance name.</summary>
	private static string? Luid(string instance)
	{
		int at = instance.IndexOf("luid_", StringComparison.Ordinal);
		if (at < 0)
		{
			return null;
		}
		at += 5;
		int end = instance.IndexOf("_phys", at, StringComparison.Ordinal);
		return end < 0 ? instance[at..] : instance[at..end];
	}

	private const uint PdhMoreData = 0x800007D2, FmtDouble = 0x200, FmtLarge = 0x400, FmtNoCap100 = 0x8000;

	[StructLayout(LayoutKind.Sequential)]
	private struct CounterItem
	{
		public IntPtr Name;
		public uint Status;
		public long Value; // a double or a 64-bit integer, by the format asked
	}

	/// <summary>Every instance of a wildcard counter with its value.</summary>
	private static List<(string Name, double Value)> Read(IntPtr counter, bool large)
	{
		var list = new List<(string, double)>();
		if (counter == IntPtr.Zero)
		{
			return list;
		}
		uint format = large ? FmtLarge : FmtDouble | FmtNoCap100;
		uint size = 0;
		int err = PdhGetFormattedCounterArrayW(counter, format, ref size, out uint count, IntPtr.Zero);
		if ((uint)err != PdhMoreData || size == 0)
		{
			return list;
		}
		IntPtr buf = Marshal.AllocHGlobal((int)size);
		try
		{
			if (PdhGetFormattedCounterArrayW(counter, format, ref size, out count, buf) != 0)
			{
				return list;
			}
			int step = Marshal.SizeOf<CounterItem>();
			for (int i = 0; i < count; i++)
			{
				CounterItem item = Marshal.PtrToStructure<CounterItem>(buf + i * step);
				if (item.Status > 1) // valid data or new data only
				{
					continue;
				}
				double v = large ? item.Value : BitConverter.Int64BitsToDouble(item.Value);
				if (double.IsNaN(v) || v < 0.0)
				{
					continue;
				}
				list.Add((Marshal.PtrToStringUni(item.Name) ?? "", v));
			}
		}
		finally
		{
			Marshal.FreeHGlobal(buf);
		}
		return list;
	}

	public void Dispose()
	{
		if (_query != IntPtr.Zero)
		{
			PdhCloseQuery(_query);
			_query = IntPtr.Zero;
		}
	}

	[DllImport("pdh.dll", CharSet = CharSet.Unicode)]
	private static extern int PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

	[DllImport("pdh.dll", CharSet = CharSet.Unicode)]
	private static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);

	[DllImport("pdh.dll")]
	private static extern int PdhCollectQueryData(IntPtr query);

	[DllImport("pdh.dll", CharSet = CharSet.Unicode)]
	private static extern int PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr buffer);

	[DllImport("pdh.dll")]
	private static extern int PdhCloseQuery(IntPtr query);
}
