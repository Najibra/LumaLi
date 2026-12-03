using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using SkiaSharp;

namespace LcdStudio.Core;

/// <summary>
/// Pit Wall: a race engineer's screen for your game, the way a pit wall watches one car and the whole field.
/// - Left, the car: the game in front, its frame rate in huge figures, the 1 % low, frame time and stutters, and a
///   live frame-time trace of the last frames as they are drawn (spikes turn red). With no game, the GPU load instead.
/// - Middle, the field: every app using the graphics card, busiest first, with its share of the GPU and the graphics
///   memory it holds; the game is lime, background apps that eat into it turn orange, and tags say what an app is
///   doing on the card (GAME, REC for encoding, VIDEO, AI for compute).
/// - Right, the tank: graphics memory as one bar split into the game, everything else and what is free, the card's
///   temperature, load and power, and the engineer's call: one line saying what matters most right now.
/// Rows and bars glide on springs; a new reading never jumps.
/// </summary>
public sealed partial class ScreenRenderer
{
	private static readonly SKColor PwBack = new(10, 12, 15), PwPanel = new(19, 23, 28), PwLine = new(34, 41, 49), PwInk = new(236, 241, 245),
		PwDim = new(112, 124, 136), PwFaint = new(58, 66, 76), PwLime = new(198, 255, 61), PwOrange = new(255, 138, 42), PwRed = new(255, 70, 64), PwBlue = new(90, 170, 255);

	private const string PwCap = "Bahnschrift SemiBold", PwCond = "Bahnschrift SemiCondensed", PwFig = "Bahnschrift";

	private double _pwAt = double.NaN, _pwDt;

	private SKImage? _pwBase;

	private bool DrawPitWall(Graphics g, Widget w, RectangleF r, double t)
	{
		if (w.Effect != "pitwall" || w.Kind != WidgetKind.Panel)
		{
			return false;
		}
		PitWall(g, t);
		return true;
	}

	private void PitWall(Graphics g, double t)
	{
		double dt = double.IsNaN(_pwAt) ? 0.0 : Math.Clamp(t - _pwAt, 0.0, 0.25);
		_pwAt = t;
		_pwDt = dt;
		GpuAppsSnapshot? snap = _sensors.GpuAppsNow;
		SkiaDraw(g, new Rectangle(0, 0, _w, _h), c =>
		{
			_pwBase ??= PwMakeBase();
			c.DrawImage(_pwBase, 0f, 0f);
			PwCar(c, t);
			PwField(c, snap);
			PwTank(c, snap, t);
		});
	}

	// ---------- left: the game ----------

	private void PwCar(SKCanvas c, double t)
	{
		const float x0 = 40f, x1 = 600f;
		bool gaming = _sensors.Get("game.fps").HasValue;
		string name = gaming ? (_sensors.Text("game.name") ?? "Game") : "No game in front";
		// a live dot: lime and breathing while a game draws, grey otherwise
		float pulse = gaming ? 0.55f + 0.45f * (float)Math.Abs(Math.Sin(t * 2.4)) : 0.35f;
		using (var dot = new SKPaint { IsAntialias = true, Color = (gaming ? PwLime : PwDim).WithAlpha((byte)(255 * pulse)) })
		{
			c.DrawCircle(x0 + 6f, 44f, 6f, dot);
		}
		McText(c, gaming ? "IN GAME" : "STANDING BY", x0 + 22f, 36f, 16f, gaming ? PwLime : PwDim, track: 2f, font: PwCap);
		McText(c, PwFit(name.ToUpperInvariant(), 24), x0, 66f, 34f, PwInk, track: 0.5f, font: PwCap);

		if (gaming)
		{
			float fps = McEased("pw.fps", Val("game.fps"), _pwDt, 4.0);
			SKRect big = McText(c, Math.Round(fps).ToString("0", CultureInfo.InvariantCulture), x0 - 4f, 118f, 150f, PwInk, font: PwFig);
			McText(c, "FPS", big.Right + 12f, big.Bottom, 22f, PwLime, track: 2f, font: PwCap, bottom: true);
			// the three that tell smooth from fast
			float sx = 400f;
			PwStat(c, sx, 122f, "1% LOW", _sensors.Get("game.low") is float low ? low.ToString("0", CultureInfo.InvariantCulture) : "--", low1Color());
			PwStat(c, sx, 172f, "FRAME", _sensors.Get("game.frametime") is float ft ? ft.ToString("0.0", CultureInfo.InvariantCulture) + " ms" : "--", PwInk);
			int stutters = (int)(_sensors.Get("game.stutter") ?? 0f);
			PwStat(c, sx, 222f, "STUTTERS", _sensors.Get("game.stutter").HasValue ? stutters.ToString(CultureInfo.InvariantCulture) : "--", stutters >= 3 ? PwRed : stutters > 0 ? PwOrange : PwInk);
			SKColor low1Color()
			{
				float? l = _sensors.Get("game.low");
				return l.HasValue && fps > 0f && l.Value < fps * 0.5f ? PwOrange : PwInk;
			}
			PwFrameTrace(c, new SKRect(x0, 300f, x1, 440f));
		}
		else
		{
			float load = McEased("pw.load", Val("gpu.load"), _pwDt, 3.0);
			SKRect big = McText(c, Math.Round(load).ToString("0", CultureInfo.InvariantCulture), x0 - 4f, 118f, 150f, PwInk, font: PwFig);
			McText(c, "% GPU", big.Right + 12f, big.Bottom, 22f, PwDim, track: 2f, font: PwCap, bottom: true);
			McText(c, "Start a game: its frame rate,", x0, 246f, 20f, PwDim, font: PwCond);
			McText(c, "lows and frame times show here.", x0, 272f, 20f, PwDim, font: PwCond);
			PwLoadTrace(c, new SKRect(x0, 340f, x1, 440f));
		}
	}

	private void PwStat(SKCanvas c, float x, float y, string label, string value, SKColor color)
	{
		McText(c, label, x, y, 14f, PwDim, track: 1.6f, font: PwCap);
		McText(c, value, x, y + 18f, 26f, color, font: PwCap);
	}

	/// <summary>The game's last frames, one bar each, newest on the right; taller is slower, spikes are red.</summary>
	private void PwFrameTrace(SKCanvas c, SKRect P)
	{
		float[] ms = _sensors.GameFrameTimes(220);
		McText(c, "FRAME TIMES", P.Left, P.Top - 22f, 13f, PwDim, track: 1.6f, font: PwCap);
		using var p = new SKPaint { IsAntialias = true };
		p.Color = PwLine;
		c.DrawRect(P.Left, P.Bottom, P.Width, 1.5f, p);
		if (ms.Length < 4)
		{
			McText(c, "Run LumaLi as administrator to see each frame", P.Left, P.MidY - 10f, 17f, PwFaint, font: PwCond);
			return;
		}
		float[] sorted = (float[])ms.Clone();
		Array.Sort(sorted);
		float median = sorted[sorted.Length / 2];
		// the scale: twice the typical frame, at least 20 ms, so a smooth game sits at half height and spikes stand out
		float top = Math.Max(20f, median * 2.6f);
		top = McEased("pw.ftscale", top, _pwDt, 1.0);
		McText(c, top.ToString("0", CultureInfo.InvariantCulture) + " ms", P.Right, P.Top - 22f, 13f, PwFaint, align: 1, track: 1f, font: PwCap);
		// a dashed line at the typical frame time
		float my = P.Bottom - Math.Clamp(median / top, 0f, 1f) * P.Height;
		using (var dash = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1f, Color = PwFaint, PathEffect = SKPathEffect.CreateDash(new[] { 4f, 5f }, 0f) })
		{
			c.DrawLine(P.Left, my, P.Right, my, dash);
		}
		float step = P.Width / 220f;
		for (int i = 0; i < ms.Length; i++)
		{
			float x = P.Right - (ms.Length - i) * step;
			float h = Math.Clamp(ms[i] / top, 0.02f, 1f) * P.Height;
			bool spike = ms[i] >= 25f && ms[i] > median * 2f;
			p.Color = spike ? PwRed : i >= ms.Length - 3 ? PwInk : PwLime.WithAlpha(200);
			c.DrawRect(x, P.Bottom - h, Math.Max(1.5f, step - 1f), h, p);
		}
	}

	/// <summary>With no game: the GPU load over the last two minutes, as a filled line.</summary>
	private void PwLoadTrace(SKCanvas c, SKRect P)
	{
		float[] h = _sensors.History("gpu.load");
		McText(c, "GPU LOAD, 2 MIN", P.Left, P.Top - 22f, 13f, PwDim, track: 1.6f, font: PwCap);
		using var p = new SKPaint { IsAntialias = true };
		p.Color = PwLine;
		c.DrawRect(P.Left, P.Bottom, P.Width, 1.5f, p);
		if (h.Length < 2)
		{
			return;
		}
		using var path = new SKPath();
		for (int i = 0; i < h.Length; i++)
		{
			float x = P.Left + P.Width * i / (h.Length - 1);
			float y = P.Bottom - Math.Clamp(h[i] / 100f, 0f, 1f) * P.Height;
			if (i == 0)
			{
				path.MoveTo(x, y);
			}
			else
			{
				path.LineTo(x, y);
			}
		}
		using (var fill = new SKPath(path))
		{
			fill.LineTo(P.Right, P.Bottom);
			fill.LineTo(P.Left, P.Bottom);
			fill.Close();
			using var sh = SKShader.CreateLinearGradient(new SKPoint(0f, P.Top), new SKPoint(0f, P.Bottom), new[] { PwBlue.WithAlpha(90), PwBlue.WithAlpha(0) }, null, SKShaderTileMode.Clamp);
			using var fp = new SKPaint { IsAntialias = true, Shader = sh };
			c.DrawPath(fill, fp);
		}
		using var line = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.5f, Color = PwBlue, StrokeJoin = SKStrokeJoin.Round };
		c.DrawPath(path, line);
	}

	// ---------- middle: every app on the card ----------

	private const float PwRowTop = 104f, PwRowH = 56f, PwFieldL = 668f, PwFieldR = 1372f;

	private void PwField(SKCanvas c, GpuAppsSnapshot? snap)
	{
		McText(c, "ON THE GPU", PwFieldL, 36f, 16f, PwInk, track: 2f, font: PwCap);
		McText(c, "GPU", 1220f, 74f, 13f, PwDim, align: 1, track: 1.6f, font: PwCap);
		McText(c, "MEMORY", PwFieldR, 74f, 13f, PwDim, align: 1, track: 1.6f, font: PwCap);
		if (snap == null)
		{
			string why = _sensors.GpuAppsProblem;
			McText(c, why.Length > 0 ? "Windows doesn't share per-app GPU use here" : "Reading the apps on the graphics card…", PwFieldL, PwRowTop + 16f, 20f, PwDim, font: PwCond);
			return;
		}
		bool gaming = snap.Game != null;
		// the game first, then anything GPU Guard flags (so a suspect is never pushed off the list), then the rest
		GpuGuard guard = _sensors.Guard;
		List<GpuApp> rows = snap.Apps.OrderBy((GpuApp a) => a.IsGame ? 0 : guard.LevelFor(a.Name) == "Suspicious" ? 1 : guard.LevelFor(a.Name) == "Watch" ? 2 : 3).Take(6).ToList();
		if (rows.Count == 0)
		{
			McText(c, "Nothing is using the graphics card", PwFieldL, PwRowTop + 16f, 20f, PwDim, font: PwCond);
		}
		using var p = new SKPaint { IsAntialias = true };
		for (int i = 0; i < rows.Count; i++)
		{
			GpuApp a = rows[i];
			float y = PwRowTop + i * PwRowH;
			// a background app taking a real bite while a game runs is called out in orange
			string? flag = a.IsGame ? null : guard.LevelFor(a.Name);
			bool suspect = flag == "Suspicious";
			bool thief = !suspect && (flag == "Watch" || gaming && !a.IsGame && (a.Gpu >= 5f || a.Vram >= 1.5f));
			SKColor accent = a.IsGame ? PwLime : suspect ? PwRed : thief ? PwOrange : PwInk;
			if (suspect)
			{
				// a red wash that breathes, so it is seen from across the room
				float beat = 0.5f + 0.5f * (float)Math.Sin(_pwAt * 3.0);
				p.Color = PwRed.WithAlpha((byte)(18 + 22 * beat));
				c.DrawRoundRect(new SKRect(PwFieldL - 14f, y - 6f, PwFieldR + 14f, y + PwRowH - 10f), 6f, 6f, p);
			}
			if (a.IsGame)
			{
				p.Color = PwLime.WithAlpha(22);
				c.DrawRoundRect(new SKRect(PwFieldL - 14f, y - 6f, PwFieldR + 14f, y + PwRowH - 10f), 6f, 6f, p);
			}
			McText(c, (i + 1).ToString(CultureInfo.InvariantCulture), PwFieldL, y + 8f, 18f, a.IsGame ? PwLime : PwFaint, font: PwCap);
			SKRect nm = McText(c, PwFit(a.Name, 22), PwFieldL + 34f, y + 4f, 26f, accent, font: PwCond);
			string tag = suspect ? "SUSPECT" : flag == "Watch" ? "WATCH" : thief && a.Tag.Length == 0 ? "BACKGROUND" : a.Tag;
			if (tag.Length > 0)
			{
				SKColor tc = tag == "GAME" ? PwLime : tag is "REC" or "SUSPECT" ? PwRed : thief ? PwOrange : PwBlue;
				SKRect tb = McText(c, tag, nm.Right + 22f, y + 10f, 12f, tc, track: 1.4f, font: PwCap);
				using var o = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.3f, Color = tc.WithAlpha(170) };
				c.DrawRoundRect(new SKRect(tb.Left - 8f, tb.Top - 6f, tb.Right + 8f, tb.Bottom + 6f), 4f, 4f, o);
			}
			// the GPU share as a bar under the name, and as a figure
			float share = Math.Clamp(McEased("pw.app." + a.Name, a.Gpu, _pwDt, 3.0), 0f, 100f);
			const float bl = PwFieldL + 34f, br = 1160f;
			p.Color = PwLine;
			c.DrawRoundRect(new SKRect(bl, y + 38f, br, y + 42f), 2f, 2f, p);
			p.Color = accent.WithAlpha(a.IsGame || thief ? (byte)255 : (byte)170);
			c.DrawRoundRect(new SKRect(bl, y + 38f, bl + Math.Max(3f, (br - bl) * share / 100f), y + 42f), 2f, 2f, p);
			McText(c, share < 0.5f ? "0%" : share.ToString("0", CultureInfo.InvariantCulture) + "%", 1220f, y + 8f, 24f, a.IsGame ? PwLime : suspect ? PwRed : share >= 1f ? PwInk : PwFaint, align: 1, font: PwCap);
			McText(c, PwGb(a.Vram), PwFieldR, y + 8f, 24f, a.Vram >= 0.05f ? (suspect ? PwRed : thief && a.Vram >= 1.5f ? PwOrange : PwInk) : PwFaint, align: 1, font: PwCap);
		}
		int more = snap.Apps.Count - rows.Count;
		if (more > 0)
		{
			McText(c, $"+ {more} more using the card lightly", PwFieldL + 34f, PwRowTop + 6 * PwRowH + 2f, 15f, PwFaint, track: 0.6f, font: PwCap);
		}
	}

	// ---------- right: memory, the card, the call ----------

	private void PwTank(SKCanvas c, GpuAppsSnapshot? snap, double t)
	{
		const float x0 = 1430f, x1 = 1880f;
		float total = Val("gpu.vramtotal");
		float used = snap?.VramUsed > 0f ? snap.VramUsed : Val("gpu.vram");
		float game = snap?.Game?.Vram ?? 0f;
		float others = Math.Max(0f, used - game);
		bool hasTotal = total > 0.5f;
		float free = hasTotal ? Math.Max(0f, total - used) : 0f;
		McText(c, "GRAPHICS MEMORY", x0, 36f, 16f, PwInk, track: 2f, font: PwCap);
		SKRect fig = McText(c, hasTotal ? free.ToString("0.0", CultureInfo.InvariantCulture) : used.ToString("0.0", CultureInfo.InvariantCulture), x0 - 2f, 70f, 64f, hasTotal && free < 0.75f ? PwRed : PwInk, font: PwFig);
		McText(c, hasTotal ? "GB FREE OF " + total.ToString("0", CultureInfo.InvariantCulture) : "GB IN USE", fig.Right + 12f, fig.Bottom, 16f, PwDim, track: 1.4f, font: PwCap, bottom: true);
		// one bar: the game, everything else, free
		SKRect bar = new SKRect(x0, 158f, x1, 184f);
		using var p = new SKPaint { IsAntialias = true };
		p.Color = PwLine;
		c.DrawRoundRect(bar, 5f, 5f, p);
		float scale = hasTotal ? total : Math.Max(used, 1f);
		float gw = McEased("pw.vgame", bar.Width * Math.Clamp(game / scale, 0f, 1f), _pwDt, 2.5);
		float ow = McEased("pw.vother", bar.Width * Math.Clamp(others / scale, 0f, 1f), _pwDt, 2.5);
		c.Save();
		c.ClipRoundRect(new SKRoundRect(bar, 5f, 5f), antialias: true);
		p.Color = PwLime;
		c.DrawRect(bar.Left, bar.Top, gw, bar.Height, p);
		p.Color = new SKColor(150, 162, 175);
		c.DrawRect(bar.Left + gw, bar.Top, ow, bar.Height, p);
		c.Restore();
		float ly = 198f;
		float lx = x0;
		if (game > 0f)
		{
			lx = PwKey(c, lx, ly, PwLime, "GAME " + PwGb(game));
		}
		lx = PwKey(c, lx, ly, new SKColor(150, 162, 175), (game > 0f ? "OTHERS " : "APPS ") + PwGb(others));
		if (hasTotal)
		{
			PwKey(c, lx, ly, PwLine, "FREE " + PwGb(free));
		}

		// the card
		p.Color = PwLine;
		c.DrawRect(x0, 240f, x1 - x0, 1.5f, p);
		float cw = (x1 - x0) / 3f;
		PwCell(c, x0, 256f, "TEMP", _sensors.Get("gpu.temp") is float tc ? tc.ToString("0", CultureInfo.InvariantCulture) + "°" : "--", Val("gpu.temp") >= 83f ? PwRed : PwInk);
		PwCell(c, x0 + cw, 256f, "LOAD", _sensors.Get("gpu.load") is float ld ? ld.ToString("0", CultureInfo.InvariantCulture) + "%" : "--", PwInk);
		PwCell(c, x0 + 2f * cw, 256f, "POWER", _sensors.Get("gpu.power") is float pw ? pw.ToString("0", CultureInfo.InvariantCulture) + " W" : "--", PwInk);

		// the engineer's call
		var (call, color) = PwCall(snap, hasTotal, free);
		p.Color = color.WithAlpha(26);
		SKRect box = new SKRect(x0, 328f, x1, 448f);
		c.DrawRoundRect(box, 8f, 8f, p);
		p.Color = color;
		c.DrawRect(x0, 328f, 4f, 120f, p);
		McText(c, color == PwRed && _sensors.Guard.Findings.Any((GuardFinding f) => f.Suspicious && f.Running) ? "GPU GUARD" : "THE CALL", x0 + 20f, 340f, 12f, color, track: 2f, font: PwCap);
		string[] lines = PwWrap(call, 40);
		for (int i = 0; i < lines.Length && i < 3; i++)
		{
			string line = i == 2 && lines.Length > 3 ? lines[i].TrimEnd('.', ',', ':') + "…" : lines[i];
			McText(c, line, x0 + 20f, 362f + i * 25f, 20f, PwInk, font: PwCond);
		}
	}

	/// <summary>The one thing worth knowing now, and its colour.</summary>
	private (string Text, SKColor Color) PwCall(GpuAppsSnapshot? snap, bool hasTotal, float free)
	{
		bool gaming = _sensors.Get("game.fps").HasValue;
		// GPU Guard comes before everything: a hidden program on the card is the thing to know
		GuardFinding? suspect = _sensors.Guard.Findings.FirstOrDefault((GuardFinding f) => f.Suspicious && f.Running);
		if (suspect != null)
		{
			return ($"{suspect.Name} looks like a hidden GPU user: {suspect.Reasons.FirstOrDefault() ?? "it hides its work"}. See LumaLi's Home.", PwRed);
		}
		if (hasTotal && free < 0.6f)
		{
			return (gaming ? "Memory nearly full: textures may stutter. Lower texture quality." : "Graphics memory is nearly full.", PwRed);
		}
		if (Val("gpu.temp") >= 85f)
		{
			return ("The card runs hot at " + Val("gpu.temp").ToString("0", CultureInfo.InvariantCulture) + "°. Check the fans and the airflow.", PwRed);
		}
		if (gaming && _sensors.Get("game.stutter") is float st && st >= 3f)
		{
			return ($"{st:0} stutters in 10 seconds. Something is stalling frames.", PwOrange);
		}
		if (gaming && snap != null)
		{
			GpuApp? rec = snap.Background.FirstOrDefault((GpuApp a) => a.Encode >= 2f);
			GpuApp? thief = snap.Background.Where((GpuApp a) => a.Name != "Windows desktop").OrderByDescending((GpuApp a) => a.Gpu).FirstOrDefault();
			if (thief != null && thief.Gpu >= 8f)
			{
				return ($"{thief.Name} takes {thief.Gpu:0}% of the GPU from your game.", PwOrange);
			}
			GpuApp? hog = snap.Background.OrderByDescending((GpuApp a) => a.Vram).FirstOrDefault();
			if (hog != null && hog.Vram >= 1.5f && hasTotal && free < 2f)
			{
				return ($"{hog.Name} holds {PwGb(hog.Vram)} of graphics memory.", PwOrange);
			}
			if (rec != null)
			{
				return ($"{rec.Name} is recording on the card's encoder.", PwBlue);
			}
			if (Val("gpu.load") >= 97f && _sensors.Get("game.fps") is float fps)
			{
				return ($"The GPU sets the pace: {fps:0} fps at full load.", PwLime);
			}
			if (Val("gpu.load") < 70f && Val("cpu.busiest") >= 90f)
			{
				return ("The processor holds the game back: one thread is maxed out.", PwOrange);
			}
			return ("All clear. Nothing in the background is in the way.", PwLime);
		}
		if (snap != null && snap.Apps.FirstOrDefault((GpuApp a) => a.Name != "Windows desktop") is GpuApp top && top.Gpu >= 20f)
		{
			return ($"{top.Name} is the busiest on the card at {top.Gpu:0}%.", PwBlue);
		}
		return ("The card is resting. Ready when you are.", PwLime);
	}

	private float PwKey(SKCanvas c, float x, float y, SKColor color, string text)
	{
		using var p = new SKPaint { IsAntialias = true, Color = color };
		c.DrawRoundRect(new SKRect(x, y + 1f, x + 10f, y + 11f), 2f, 2f, p);
		SKRect b = McText(c, text, x + 16f, y, 13f, PwDim, track: 1f, font: PwCap);
		return b.Right + 20f;
	}

	private void PwCell(SKCanvas c, float x, float y, string label, string value, SKColor color)
	{
		McText(c, label, x, y, 13f, PwDim, track: 1.6f, font: PwCap);
		McText(c, value, x, y + 22f, 34f, color, font: PwCap);
	}

	private static string PwGb(float gb) => gb >= 0.995f ? gb.ToString("0.0", CultureInfo.InvariantCulture) + " GB" : (gb * 1024f).ToString("0", CultureInfo.InvariantCulture) + " MB";

	private static string PwFit(string s, int max) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";

	/// <summary>Breaks a sentence into lines of at most width characters.</summary>
	private static string[] PwWrap(string s, int width)
	{
		var lines = new List<string>();
		string line = "";
		foreach (string word in s.Split(' '))
		{
			if (line.Length > 0 && line.Length + 1 + word.Length > width)
			{
				lines.Add(line);
				line = word;
			}
			else
			{
				line = line.Length == 0 ? word : line + " " + word;
			}
		}
		if (line.Length > 0)
		{
			lines.Add(line);
		}
		return lines.ToArray();
	}

	private SKImage PwMakeBase()
	{
		var info = new SKImageInfo(1920, 480, SKColorType.Bgra8888, SKAlphaType.Premul);
		using var s = SKSurface.Create(info);
		SKCanvas c = s.Canvas;
		c.Clear(PwBack);
		using var p = new SKPaint { IsAntialias = true };
		// a faint carbon weave
		p.Color = new SKColor(255, 255, 255, 5);
		for (int x = -480; x < 1920; x += 12)
		{
			c.DrawLine(x, 480f, x + 480f, 0f, p);
		}
		// three panels
		foreach (SKRect r in new[] { new SKRect(16f, 16f, 624f, 464f), new SKRect(644f, 16f, 1396f, 464f), new SKRect(1412f, 16f, 1904f, 464f) })
		{
			p.Style = SKPaintStyle.Fill;
			p.Color = PwPanel;
			c.DrawRoundRect(r, 10f, 10f, p);
			p.Style = SKPaintStyle.Stroke;
			p.StrokeWidth = 1.2f;
			p.Color = PwLine;
			c.DrawRoundRect(r, 10f, 10f, p);
		}
		p.Style = SKPaintStyle.Fill;
		// a lime timing stripe down the left edge of the game panel
		p.Color = PwLime;
		c.DrawRoundRect(new SKRect(16f, 40f, 20f, 120f), 2f, 2f, p);
		// column rule under the field's header
		p.Color = PwLine;
		c.DrawRect(PwFieldL, 94f, PwFieldR - PwFieldL, 1.2f, p);
		return s.Snapshot();
	}
}
