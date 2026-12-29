using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LcdStudio.Core;
using LcdStudio.Devices;

namespace LcdStudio;

internal static class SelfTest
{
	private static int _pass;

	private static int _fail;

	private static readonly StringBuilder Report = new StringBuilder();

	private static void Check(string name, bool ok, string detail = "")
	{
		if (ok)
		{
			_pass++;
		}
		else
		{
			_fail++;
		}
		StringBuilder report = Report;
		StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(2, 3, report);
		handler.AppendFormatted(ok ? "PASS" : "FAIL");
		handler.AppendLiteral("  ");
		handler.AppendFormatted(name);
		handler.AppendFormatted((detail.Length > 0) ? ("  — " + detail) : "");
		report.AppendLine(ref handler);
	}

	public static int Run(string[] args)
	{
		string text = args.SkipWhile((string a) => a != "--test").Skip(1).FirstOrDefault((string a) => !a.StartsWith("--")) ?? Path.Combine(AppContext.BaseDirectory, "test-output");
		Directory.CreateDirectory(text);
		try
		{
			Protocol();
		}
		catch (Exception ex)
		{
			Check("protocol", ok: false, ex.ToString());
		}
		try
		{
			Rendering(text);
		}
		catch (Exception ex2)
		{
			Check("rendering", ok: false, ex2.ToString());
		}
		try
		{
			LightingLoops();
		}
		catch (Exception ex3)
		{
			Check("lighting", ok: false, ex3.ToString());
		}
		try
		{
			Model();
		}
		catch (Exception ex4)
		{
			Check("model", ok: false, ex4.ToString());
		}
		try
		{
			VideoMemory(text);
		}
		catch (Exception ex5)
		{
			Check("video memory", ok: false, ex5.ToString());
		}
		StringBuilder report = Report;
		StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(17, 2, report);
		handler.AppendLiteral("\n");
		handler.AppendFormatted(_pass);
		handler.AppendLiteral(" passed, ");
		handler.AppendFormatted(_fail);
		handler.AppendLiteral(" failed");
		report.AppendLine(ref handler);
		File.WriteAllText(Path.Combine(text, "test-results.txt"), Report.ToString());
		Console.WriteLine(Report.ToString());
		return (_fail != 0) ? 1 : 0;
	}

	private static byte[] Decrypt(byte[] data)
	{
		using DES dES = DES.Create();
		byte[] iv = (dES.Key = Encoding.ASCII.GetBytes("slv3tuzx"));
		byte[] array = dES.DecryptCbc(data, iv, PaddingMode.None);
		int pad = array[^1];
		if (pad < 1 || pad > 8 || array.Skip(array.Length - pad).Any((byte x) => x != pad))
		{
			throw new CryptographicException("bad padding, tail " + Convert.ToHexString(array[^8..]));
		}
		return array[..^pad];
	}

	private static void Protocol()
	{
		byte[] array = new PacketBuilder(legacy: false).Build(101, PacketBuilder.BigEndian(123456));
		Check("WinUSB header is 512 bytes with A1 1A trailer", array.Length == 512 && array[510] == 161 && array[511] == 26);
		byte[] array2 = Decrypt(array[..504]);
		Check("WinUSB header decrypts to 500 bytes", array2.Length == 500, array2.Length.ToString());
		Check("WinUSB header fields", array2[0] == 101 && array2[2] == 26 && array2[3] == 109 && array2[8] == 0 && array2[9] == 1 && array2[10] == 226 && array2[11] == 64);
		byte[] array3 = new PacketBuilder(legacy: true).Build(14, 40);
		byte[] array4 = Decrypt(array3);
		Check("Fan LCD header fills 512 bytes and decrypts to 504", array3.Length == 512 && array4.Length == 504 && array4[0] == 14 && array4[8] == 40);
		PacketBuilder packetBuilder = new PacketBuilder(legacy: false);
		uint num = BitConverter.ToUInt32(Decrypt(packetBuilder.Build(1)[..504]), 4);
		uint num2 = BitConverter.ToUInt32(Decrypt(packetBuilder.Build(1)[..504]), 4);
		Check("Timestamps strictly increase", num2 > num);
		Check("Fan brightness curve", LcdLink.FanBrightness(0) == 0 && LcdLink.FanBrightness(25) == 10 && LcdLink.FanBrightness(50) == 30 && LcdLink.FanBrightness(75) == 40 && LcdLink.FanBrightness(100) == 100);
		byte[] array5 = (from i in Enumerable.Range(0, 1000)
			select (byte)(i * 7)).ToArray();
		Check("tinyuz literal stream round-trips", TinyUzDecode(TinyUz.Encode(array5)).SequenceEqual(array5));
		FanGroup fanGroup = new FanGroup();
		fanGroup.Mac = new byte[6] { 1, 2, 3, 4, 5, 6 };
		fanGroup.Channel = 8;
		fanGroup.RxType = 2;
		fanGroup.Slot = 3;
		fanGroup.FanCount = 3;
		FanGroup g = fanGroup;
		byte[] array6 = WirelessHub.PwmFrame(g, new byte[6] { 9, 9, 9, 9, 9, 9 }, 8, 100);
		Check("PWM frame matches reference layout", array6.Length == 240 && array6.Take(21).SequenceEqual(new byte[21]
		{
			18, 16, 1, 2, 3, 4, 5, 6, 9, 9,
			9, 9, 9, 9, 2, 8, 3, 255, 255, 255,
			0
		}));
		byte[] array7 = WirelessHub.PwmFrame(g, new byte[6], 8, 5);
		Check("PWM floor (14 %) and stop", array7[17] == 35 && WirelessHub.PwmFrame(g, new byte[6], 8, 0)[17] == 0);
	}

	private static byte[] TinyUzDecode(byte[] code)
	{
		byte[] code2 = code;
		List<byte> list = new List<byte>();
		int pos = 4;
		int bitIndex = -1;
		int bits = 0;
		while (pos < code2.Length && Bit() == 1)
		{
			list.Add(code2[pos++]);
		}
		return list.ToArray();
		int Bit()
		{
			if (bits == 0)
			{
				bitIndex = pos++;
				bits = 8;
			}
			int result = (code2[bitIndex] >> 8 - bits) & 1;
			bits--;
			return result;
		}
	}

	private static void Rendering(string dir)
	{
		using Sensors sensors = new Sensors();
		(string, float)[] array = new(string, float)[17]
		{
			("cpu.load", 17f),
			("gpu.load", 1f),
			("gpu.power", 36f),
			("gpu.temp", 29f),
			("ram.load", 18f),
			("cpu.temp", 61f),
			("ram.used", 17.4f),
			("ram.total", 93.7f),
			("net.down", 3.2f),
			("net.up", 0.4f),
			("cpu.clock", 5025f),
			("gpu.clock", 2655f),
			("gpu.vram", 2.1f),
			("cpu.busiest", 40f),
			("group1.rpm", 1030f),
			("group1.duty", 50f),
			("group1.fans", 3f)
		};
		for (int i = 0; i < array.Length; i++)
		{
			(string, float) tuple = array[i];
			string item = tuple.Item1;
			float item2 = tuple.Item2;
			for (int j = 0; j < 30; j++)
			{
				sensors.Set(item, item2 + (float)Math.Sin((double)j / 3.0) * item2 * 0.2f);
			}
		}
		for (int k = 1; k <= 16; k++)
		{
			sensors.Set($"cpu.core{k}", k * 37 % 100);
		}
		using Faces faces = new Faces();
		string[] names = Faces.Names;
		foreach (string text in names)
		{
			(string, string) tuple2 = Faces.DefaultColors(text);
			string item3 = tuple2.Item1;
			string item4 = tuple2.Item2;
			FanScreen fan = new FanScreen
			{
				Face = text,
				Sensor = "cpu.load",
				Color1 = item3,
				Color2 = item4
			};
			using Bitmap bitmap = faces.Render(fan, 17f, 1.0);
			using Bitmap b = faces.Render(fan, 17f, 1.7);
			byte[] array2 = Imaging.Jpeg(bitmap, 85);
			bitmap.Save(Path.Combine(dir, "face-" + text.Replace(' ', '-').Replace('/', '-') + ".png"), ImageFormat.Png);
			Check($"Face {text}: 400×400, JPEG {array2.Length / 1024} KB fits fan packet", bitmap.Width == 400 && bitmap.Height == 400 && array2.Length <= 101888);
			bool flag;
			switch (text)
			{
			case "Clock":
			case "Dot Time":
			case "Rolling Time":
			case "Station Clock":
			case "Sport Dial":
			case "Image / GIF":
			case "Lottie Gauge":
			case "Carved":
				flag = true;
				break;
			default:
				flag = false;
				break;
			}
			if (!flag)
			{
				Check("Face " + text + " animates", !SamePixels(bitmap, b));
			}
		}
		{
			// following a reading: calm leaves the effect as it is; fully hot takes the hot colours and a quicker pace;
			// halfway the colour is still vivid, turned round the colour wheel rather than mixed toward grey
			var l = new LightingSettings();
			EffectSettings aurora = Lighting.DefaultsFor("Aurora");
			EffectSettings calm = Lighting.Warmed(aurora, l, 0), hotSet = Lighting.Warmed(aurora, l, Lighting.ReactSteps);
			Color half = Lighting.HueMix(Imaging.Hex("#3affc8", Color.Cyan), Imaging.Hex(l.ReactHot1, Color.Orange), 0.5);
			int hi = Math.Max((int)half.R, Math.Max((int)half.G, (int)half.B)), lo = Math.Min((int)half.R, Math.Min((int)half.G, (int)half.B));
			double sat = (hi - lo) / (double)Math.Max(1, hi);
			Check($"Reactive fan lights: calm unchanged, hot {hotSet.Color1}/{hotSet.Color2} at speed {hotSet.Speed}, halfway {Imaging.Hex(half)}",
				calm.Color1 == aurora.Color1 && calm.Speed == aurora.Speed && hotSet.Color1 == l.ReactHot1 && hotSet.Color2 == l.ReactHot2 && hotSet.Speed > aurora.Speed && sat > 0.7);
		}
		{
			// fan order: "2,1,3" puts the effect's first ring on controller fan 2
			int[]? order = Lighting.ParseOrder("2,1,3", 3);
			var ident = Lighting.IdentifyFrame(3, 26);
			var moved = Lighting.Reorder(ident, 26, order)[0];
			bool ok = order != null && moved[26].R == 255 && moved[26].G == 0 && moved[0].G == 255 && moved[52].B == 255
				&& Lighting.ParseOrder("1,1,3", 3) == null && Lighting.ParseOrder("1,2", 3) == null && Lighting.ParseOrder("3 2 1", 3) != null
				&& ReferenceEquals(Lighting.Reorder(ident, 26, Lighting.ParseOrder("1,2,3", 3)), ident);
			Check("Fan order moves each ring to the fan that sits there", ok);
		}
		{
			// shuffle: every item comes up once a round, and never the same one twice in a row
			bool fair = true, noRepeat = true;
			int last = -1;
			for (long turn = 0; turn < 400; turn++)
			{
				int i = FanScreen.ShuffledIndex(turn, 4);
				noRepeat &= i != last;
				last = i;
			}
			for (long round = 0; round < 50; round++)
			{
				fair &= Enumerable.Range(0, 4).Select((int k) => FanScreen.ShuffledIndex(round * 4 + k, 4)).Distinct().Count() == 4;
			}
			var fan = new FanScreen { Playlist = new List<string> { "a.mp4", "b.gif", "c.png" }, Shuffle = false, PlaylistSeconds = 10 };
			Check("Playlist shuffle: each upload once a round, no repeats back to back, in-order turns", fair && noRepeat && fan.ActiveBackground(0) == "a.mp4" && fan.ActiveBackground(15) == "b.gif" && fan.ActiveBackground(25) == "c.png" && fan.ActiveBackground(35) == "a.mp4");
		}
		{
			// what the fan loop draws from is a full copy: the playlist, gauge style and warning reach the fan itself
			var f = new FanScreen { Serial = "x", GaugeStyle = "Needle", WarnAt = 80f, Playlist = new List<string> { "a.png", "b.png" } };
			FanScreen s = f.Snapshot();
			f.Playlist.Add("c.png");
			Check("Fan frames draw from every setting (playlist, gauge style, warning)", s.HasPlaylist && s.Playlist.Count == 2 && s.GaugeStyle == "Needle" && s.WarnAt == 80f && s.Serial == "x"
				&& LcdStudio.Native.WinUsb.IsFanScreen(LcdStudio.Native.DeviceKind.FlexLcd) && !LcdStudio.Native.WinUsb.IsFanScreen(LcdStudio.Native.DeviceKind.Screen));
		}
		{
			// a Lancool 207 Digital's screen gets every layout whole on its 720 × 1472 panel, wide or vertical, either way up
			using Bitmap wide = new Bitmap(1920, 480), tall = new Bitmap(480, 1920);
			using (Graphics g = Graphics.FromImage(wide)) g.Clear(Color.Red);
			using Bitmap a = LcdStudio.Core.Engine.CaseFrame(wide, portrait: false, flip: false);
			using Bitmap b = LcdStudio.Core.Engine.CaseFrame(tall, portrait: true, flip: true);
			// turned a quarter: the layout runs down the middle column, with a darkened copy at the sides
			Color mid = a.GetPixel(360, 736), side = a.GetPixel(10, 736);
			Check("Lancool 207 screen: layouts fitted whole to 720 × 1472, edges a dim copy", a.Width == 720 && a.Height == 1472 && b.Width == 720 && b.Height == 1472
				&& mid.R > 240 && side.R > 20 && side.R < 140 && LcdStudio.Devices.LcdLink.PanelSize(LcdStudio.Native.DeviceKind.CaseLcd) == new Size(720, 1472));
		}
		{
			// starting as administrator: a logon task with no time limit, not stopped on battery, that parses as XML
			string xml = LcdStudio.UI.ElevatedStartup.TaskXml("C:\\Apps & Tools\\LumaLi.exe", "PC\\me");
			bool parses;
			try
			{
				System.Xml.Linq.XDocument.Parse(xml.Substring(xml.IndexOf("<Task", StringComparison.Ordinal)));
				parses = true;
			}
			catch
			{
				parses = false;
			}
			Check("Start as administrator task: logon, highest rights, no time limit", parses && xml.Contains("<RunLevel>HighestAvailable</RunLevel>") && xml.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>")
				&& xml.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>") && xml.Contains("Apps &amp; Tools") && xml.Contains("<Arguments>--tray</Arguments>"));
		}
		{
			// a wired TL LCD packet as lian-li-linux builds it: report 2, command, total size, packet number, length
			byte[] pk = LcdStudio.Devices.TlLcdLink.Build(0x46, 70000, 3, new byte[600]);
			Check("Wired TL LCD packet header", pk.Length == 512 && pk[0] == 2 && pk[1] == 0x46 && pk[2] == 0 && pk[3] == 1 && pk[4] == 0x11 && pk[5] == 0x70
				&& pk[8] == 3 && pk[9] == 1 && pk[10] == 0xF5);
		}
		{
			// game profiles survive a save and load, and an old settings file without them loads with none
			var s = new Settings();
			s.GameProfiles.Add(new GameProfile { Game = "Carpenter", Title = "Carpenter Sim", Layout = "Neon" });
			Settings back = System.Text.Json.JsonSerializer.Deserialize<Settings>(System.Text.Json.JsonSerializer.Serialize(s))!;
			Settings old = System.Text.Json.JsonSerializer.Deserialize<Settings>("{\"Layout\":\"Void\"}")!;
			Check("Game profiles save and load", back.GameProfiles.Count == 1 && back.GameProfiles[0].Game == "Carpenter" && back.GameProfiles[0].Layout == "Neon" && old.GameProfiles.Count == 0);
		}
		{
			// smart settings survive a save; an old file without them loads with auto mode off and the health watch on
			var s = new Settings();
			s.Smart.AutoMode = true;
			s.Smart.GamingLayout = "Void";
			s.Smart.WatchingEffect = "Aurora";
			Settings back = System.Text.Json.JsonSerializer.Deserialize<Settings>(System.Text.Json.JsonSerializer.Serialize(s))!;
			Settings old = System.Text.Json.JsonSerializer.Deserialize<Settings>("{\"Layout\":\"Void\"}")!;
			Check("Smart settings save and load", back.Smart.AutoMode && back.Smart.LayoutFor(Activity.Gaming) == "Void" && back.Smart.EffectFor(Activity.Watching) == "Aurora"
				&& back.Smart.LayoutFor(Activity.Working) == "" && !old.Smart.AutoMode && old.Smart.HealthWatch);
		}
		{
			// a mostly blue picture with an orange patch gives blue first and orange second; a grey one a soft white
			using Bitmap pic = new Bitmap(64, 36);
			using (Graphics g = Graphics.FromImage(pic))
			{
				g.Clear(Color.FromArgb(20, 60, 220));
				g.FillRectangle(Brushes.DarkOrange, 0, 0, 20, 36);
			}
			Color[] p = MonitorColors.Palette(pic);
			using Bitmap grey = new Bitmap(64, 36);
			using (Graphics g = Graphics.FromImage(grey))
			{
				g.Clear(Color.Gray);
			}
			Color[] q = MonitorColors.Palette(grey);
			Check("Monitor colours: the main hues, vivid", p.Length == 2 && Math.Abs(p[0].GetHue() - 227) < 15 && Math.Abs(p[1].GetHue() - 33) < 15 && p[0].GetBrightness() > 0.5f
				&& q[0].R > 190 && q[0].G > 190 && q[0].B > 190);
		}
		{
			// two calm weeks, then three warm days: one dust note for the graphics card at rest; a fan group slower at the same duty
			var hw = new HealthWatch();
			var sens = new Sensors();
			DateTime day0 = new DateTime(2026, 1, 1, 12, 0, 0);
			for (int d = 0; d < 17; d++)
			{
				for (int m = 0; m < 30; m++)
				{
					sens.Set("gpu.load", 5f);
					sens.Set("gpu.temp", d < 14 ? 34f : 42f);
					sens.Set("group1.duty", 50f);
					sens.Set("group1.rpm", d < 14 ? 1200f : 900f);
					hw.Add(sens, day0.AddDays(d).AddMinutes(m));
				}
			}
			List<string> notes = hw.Notes();
			var fresh = new HealthWatch();
			fresh.Add(sens, day0);
			Check("Health watch: dust and a slow fan", notes.Count == 2 && notes.Any((string n) => n.Contains("graphics card at rest") && n.Contains("8 °C")) && notes.Any((string n) => n.Contains("Fan group 1"))
				&& fresh.Notes().Count == 0);
		}
		{
			// past its Warn at level the gauge turns the warning colour; a fan with no level stays in its own colours
			(string g1, string g2) = Faces.DefaultColors("Lottie Gauge");
			FanScreen plain = new FanScreen { Serial = "warn-off", Face = "Lottie Gauge", Sensor = "cpu.load", Color1 = g1, Color2 = g2 };
			FanScreen warned = new FanScreen { Serial = "warn-on", Face = "Lottie Gauge", Sensor = "cpu.load", Color1 = g1, Color2 = g2, WarnAt = 80f, WarnColor = "#ff5a3c" };
			using Bitmap calm = faces.Render(plain, 90f, 1.0);
			using Bitmap hot = faces.Render(warned, 90f, 1.0);
			hot.Save(Path.Combine(dir, "face-Lottie-Gauge-warning.png"), ImageFormat.Png);
			// the face as a whole: cyan to pink normally, warm (more red, less blue) once warning
			static (double R, double B) Mean(Bitmap m)
			{
				double r = 0, bl = 0;
				for (int py = 0; py < m.Height; py += 4)
				{
					for (int px = 0; px < m.Width; px += 4)
					{
						Color p = m.GetPixel(px, py);
						r += p.R;
						bl += p.B;
					}
				}
				double n = (m.Width / 4) * (m.Height / 4);
				return (r / n, bl / n);
			}
			var (ar, ab) = Mean(calm);
			var (br, bb) = Mean(hot);
			Check($"Gauge turns its warning colour past Warn at  — red {ar:0}→{br:0}, blue {ab:0}→{bb:0}", br >= ar && bb < ab * 0.8);
		}
		ScreenRenderer renderer = new ScreenRenderer(sensors);
		try
		{
			foreach (ScreenLayout item5 in Templates.All())
			{
				using Bitmap bitmap2 = renderer.Render(item5, 2.0);
				// the panel takes 480 × 1920: a wide frame is turned a quarter, a vertical one goes as drawn
				using Bitmap bitmap3 = item5.Portrait ? (Bitmap)bitmap2.Clone() : Imaging.Rotated(bitmap2, 90);
				byte[] array3 = Imaging.Jpeg(bitmap3, 90);
				bitmap2.Save(Path.Combine(dir, "screen-" + item5.Name.Replace(' ', '-') + ".png"), ImageFormat.Png);
				Check($"Template {item5.Name}: native 480×1920, JPEG {array3.Length / 1024} KB < 500 KB", bitmap3.Width == 480 && bitmap3.Height == 1920 && array3.Length < 512000);
				string text2 = string.Join(" ", from w in item5.Widgets
					where w.Kind == WidgetKind.Text
					select renderer.Resolve(w.Text));
				Check("Template " + item5.Name + ": tokens resolved", !text2.Contains('{'), (text2.Length > 80) ? text2.Substring(0, 80) : text2);
			}
			using Bitmap bitmap4 = new Bitmap(20, 10);
			bitmap4.SetPixel(0, 0, Color.Red);
			using Bitmap bitmap5 = Imaging.Rotated(bitmap4, 90);
			Check("Rotation 90° clockwise puts top-left at top-right", bitmap5.Width == 10 && bitmap5.Height == 20 && bitmap5.GetPixel(9, 0).R > 200);
		}
		finally
		{
			if (renderer != null)
			{
				((IDisposable)renderer).Dispose();
			}
		}
	}

	private static bool SamePixels(Bitmap a, Bitmap b)
	{
		for (int i = 0; i < a.Height; i += 7)
		{
			for (int j = 0; j < a.Width; j += 7)
			{
				if (a.GetPixel(j, i) != b.GetPixel(j, i))
				{
					return false;
				}
			}
		}
		return true;
	}

	private static void LightingLoops()
	{
		string[] effects = Lighting.Effects;
		foreach (string text in effects)
		{
			EffectSettings s = Lighting.DefaultsFor(text);
			int[] array = new int[3] { 2, 3, 4 };
			foreach (int num in array)
			{
				(List<(byte R, byte G, byte B)[]> Frames, int Ticks) tuple = Lighting.FanLoop(text, s, num);
				List<(byte, byte, byte)[]> item = tuple.Frames;
				int item2 = tuple.Ticks;
				int num2 = item.Count * num * 26 * 3;
				if (num2 > 8192)
				{
					Check($"Effect {text} with {num} fans stays within the fans' 8 KB buffer", ok: false, num2.ToString());
				}
				int num3 = TinyUz.Encode(new byte[num2]).Length;
				if (num == 3)
				{
					Check($"Effect {text}: {item.Count} frames, {num3} bytes ≤ 12288, {item2} ticks", num3 <= 12288 && item2 >= 16);
				}
				else if (num3 > 12288)
				{
					Check($"Effect {text} with {num} fans fits", ok: false, num3.ToString());
				}
			}
		}
	}

	private static void VideoMemory(string dir)
	{
		const int Frames = 32, FrameBytes = 1 << 20;
		string clip = Path.Combine(dir, $"{Guid.NewGuid():N}.mp4");
		using var picture = new Bitmap(192, 48);
		var frames = new List<byte[]>();
		foreach (Color colour in new[] { Color.Black, Color.White })
		{
			using (Graphics g = Graphics.FromImage(picture))
			{
				g.Clear(colour);
			}

			byte[] frame = Imaging.Jpeg(picture, 85);
			Array.Resize(ref frame, FrameBytes);
			frames.Add(frame);
		}

		try
		{
			File.WriteAllBytes(clip, Array.Empty<byte>());
			using (var w = new BinaryWriter(File.Create(VideoClip.CachePath(clip))))
			{
				w.Write(0x46564C4C);
				w.Write(30.0);
				w.Write(picture.Width);
				w.Write(picture.Height);
				w.Write(Frames);
				for (int i = 0; i < Frames; i++)
				{
					w.Write(FrameBytes);
					w.Write(frames[i % 2]);
				}
			}

			using var sensors = new Sensors();
			using var first = new ScreenRenderer(sensors);
			using var second = new ScreenRenderer(sensors);
			var video = new ScreenLayout { Background = "image", Image = clip };
			var still = new ScreenLayout { Background = "solid" };

			first.Render(still, 0.0).Dispose();
			second.Render(still, 0.0).Dispose();
			long before = GC.GetTotalMemory(forceFullCollection: true);

			first.Render(video, 0.0).Dispose();
			second.Render(video, 0.0).Dispose();
			long both = GC.GetTotalMemory(forceFullCollection: true) - before;

			first.Render(still, 0.0).Dispose();
			long one = GC.GetTotalMemory(forceFullCollection: true) - before;
			float brightness;
			using (Bitmap next = second.Render(video, 0.05))
			{
				brightness = next.GetPixel(next.Width / 2, next.Height / 2).GetBrightness();
			}

			second.Render(still, 0.0).Dispose();
			long none = GC.GetTotalMemory(forceFullCollection: true) - before;

			const long Clip = (long)Frames * FrameBytes;
			Check("Two layouts showing a video share one copy of its frames", both >= Clip && both < 2 * Clip, $"{both >> 20} MB");
			Check("A video keeps playing in one place after another lets it go", one >= Clip && brightness > 0.9f, $"{one >> 20} MB, brightness {brightness:0.0}");
			Check("A video's frames are let go once nothing shows it", none < FrameBytes, $"{none >> 20} MB");
		}
		finally
		{
			VideoClip.Forget(clip);
			File.Delete(clip);
		}
	}

	private static void Model()
	{
		var rotation = new RotationSettings { Enabled = true, Minutes = 5, Layouts = new List<string> { "A", "Gone", "B" } };
		DateTime at = new DateTime(2026, 11, 4, 10, 0, 0);
		string? r1 = rotation.Now(at, n => n != "Gone"), r2 = rotation.Now(at.AddMinutes(5), n => n != "Gone");
		Check("Layout rotation takes turns by the clock and skips missing layouts", r1 != null && r2 != null && r1 != r2 && r1 != "Gone" && r2 != "Gone"
			&& new RotationSettings { Enabled = true, Layouts = new List<string> { "A" } }.Now(at, _ => true) == null);
		Check("Update check reads release tags", Updates.Parse("v1.3.2") == new Version(1, 3, 2) && Updates.Parse("1.4") == new Version(1, 4, 0) && Updates.Parse("beta") == null);
		Check("Weather codes read as words and icon kinds", Weather.Describe(63) == "Rain" && Weather.KindOf(95) == "Storm" && Weather.KindOf(2) == "Partly" && Weather.KindOf(0) == "Clear");
		ScreenLayout screenLayout = Templates.All()[0];
		ScreenLayout screenLayout2 = Store.LayoutFromJson(Store.ToJson(screenLayout));
		Check("Layout JSON round-trip", screenLayout2 != null && screenLayout2.Widgets.Count == screenLayout.Widgets.Count && screenLayout2.Widgets[3].Sensor == screenLayout.Widgets[3].Sensor);
		FanScreen o = new FanScreen
		{
			Face = "Molten Glass",
			Sensor = "gpu.load",
			Rotation = 180,
			Color1 = "#111111"
		};
		FanScreen fanScreen = new FanScreen
		{
			Face = "Glass Slab",
			Sensor = "gpu.power",
			Rotation = 90,
			Label = "keep"
		};
		fanScreen.CopyLookFrom(o);
		Check("Use this look on all fans keeps sensor, label and rotation", fanScreen.Face == "Molten Glass" && fanScreen.Color1 == "#111111" && fanScreen.Sensor == "gpu.power" && fanScreen.Rotation == 90 && fanScreen.Label == "keep");
		using (Engine engine = new Engine())
		{
			CoolingSettings cooling = engine.Settings.Cooling;
			cooling.Mode = "Auto";
			cooling.AutoSensor = "gpu.temp";
			cooling.MinPercent = 25;
			cooling.StartAt = 40;
			cooling.FullAt = 85;
			Check("Automatic with no reading ever goes to 100 %", engine.TargetPercent(out string why) == 100.0);
			engine.Sensors.Set("gpu.temp", 40f);
			Check("Automatic follows the curve (40 °C → lowest speed)", Math.Abs(engine.TargetPercent(out why).Value - 25.0) < 0.01);
			engine.Sensors.Set("gpu.temp", 62.5f);
			Check("Automatic halfway (62.5 °C → 62.5 %)", Math.Abs(engine.TargetPercent(out why).Value - 62.5) < 0.01);
			engine.Sensors.Backdate("gpu.temp", 4.0);
			Check("A 4 s old reading still counts", engine.TargetPercent(out why).Value < 100.0);
			engine.Sensors.Backdate("gpu.temp", 6.0);
			Check("A reading lost for over 5 s gives 100 %", engine.TargetPercent(out why) == 100.0);
			cooling.Mode = "Hold";
			Check("Hold never controls the fans", !engine.TargetPercent(out why).HasValue);
		}
		Check("Preset speeds", CoolingSettings.PresetPercent("Full", 0) == 100 && CoolingSettings.PresetPercent("Custom", 63) == 63 && CoolingSettings.PresetPercent("Hold", 0) == -1);
	}
}
