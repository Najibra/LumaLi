using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using SkiaSharp;

namespace LcdStudio.Core;

/// <summary>
/// EV Charger: a VW ID. Buzz charging, driven by the external.ev.* values a charger bridge pipes in (see
/// Test-LumaLiEvCharger.ps1).
/// - Centre: the van, dim and grey, filling with colour from the nose backwards as the battery charges, with a light
///   edge at the charge level; while charging, light runs down a cable into the charge port, faster at higher power.
/// - Left: vehicle, a status pill, the state of charge as big figures over a segmented bar, time left and ready-by.
/// - Right: the charging power with its history, and tiles for energy, cost, range added, current, voltage and the
///   connector's temperature (amber, then red as it heats).
/// The colours follow the charger's status (available, connected, charging, finishing, fault) and ease over when it
/// changes. With no readings coming in, everything dims and says it is waiting for the charger.
/// </summary>
public sealed partial class ScreenRenderer
{
	private const string EvCap = "Bahnschrift SemiBold", EvThin = "Montserrat Light", EvCond = "Bahnschrift SemiCondensed";

	/// <summary>The charger counts as gone when its battery level hasn't been sent for this long (seconds).</summary>
	private const double EvStaleAfter = 15.0;

	private static readonly SKColor EvIdle = new(120, 140, 170), EvConnected = new(0, 176, 240), EvCharging = new(0, 224, 196),
		EvDone = new(96, 224, 120), EvFault = new(255, 72, 72), EvWarm = new(255, 176, 46);

	private static SKImage? _evVan;

	private static SKRect _evVanArea;

	private static readonly object EvGate = new();

	private double _evAt = double.NaN, _evPhase, _evPulse;

	private SKColor _evColor = EvIdle;

	private bool DrawEvCharger(Graphics g, Widget w, RectangleF r, double t)
	{
		if (w.Effect != "evcharger" || w.Kind != WidgetKind.Panel)
		{
			return false;
		}
		EvCharger(g, t);
		return true;
	}

	/// <summary>The van from the bundled picture, cropped to where its pixels are (the picture is mostly clear space).</summary>
	private static SKImage? EvLoadVan()
	{
		lock (EvGate)
		{
			if (_evVan != null)
			{
				return _evVan;
			}
			using Stream? s = Assembly.GetExecutingAssembly().GetManifestResourceStream("ID_Buzz.png");
			if (s == null)
			{
				return null;
			}
			using SKBitmap? bmp = SKBitmap.Decode(s);
			if (bmp == null)
			{
				return null;
			}
			int minX = bmp.Width, minY = bmp.Height, maxX = -1, maxY = -1;
			for (int y = 0; y < bmp.Height; y++)
			{
				for (int x = 0; x < bmp.Width; x++)
				{
					if (bmp.GetPixel(x, y).Alpha > 24)
					{
						minX = Math.Min(minX, x);
						maxX = Math.Max(maxX, x);
						minY = Math.Min(minY, y);
						maxY = Math.Max(maxY, y);
					}
				}
			}
			if (maxX < 0)
			{
				return null;
			}
			var area = new SKRectI(minX, minY, maxX + 1, maxY + 1);
			using SKImage full = SKImage.FromBitmap(bmp);
			_evVanArea = new SKRect(0f, 0f, area.Width, area.Height);
			return _evVan = full.Subset(area);
		}
	}

	private void EvCharger(Graphics g, double t)
	{
		double dt = double.IsNaN(_evAt) ? 0.0 : Math.Clamp(t - _evAt, 0.0, 0.25);
		_evAt = t;
		DateTime now = Faces.PreviewClock.HasValue ? Faces.PreviewClock.Value.AddSeconds(t) : DateTime.Now;

		bool online = _sensors.Get("external.ev.soc").HasValue && _sensors.Age("external.ev.soc") < EvStaleAfter;
		string status = online ? (_sensors.Text("external.ev.status") ?? "") : "";
		string mode = online ? (_sensors.Text("external.ev.mode") ?? "") : "";
		string vehicle = _sensors.Text("external.ev.vehicle") ?? "VW ID. Buzz";
		bool charging = online && status.Contains("charging", StringComparison.OrdinalIgnoreCase);
		bool fault = online && status.Contains("fault", StringComparison.OrdinalIgnoreCase);
		bool done = online && status.Contains("finishing", StringComparison.OrdinalIgnoreCase);
		bool plugged = online && (charging || done || status.Contains("connected", StringComparison.OrdinalIgnoreCase));

		SKColor want = !online ? new SKColor(70, 80, 100) : fault ? EvFault : charging ? EvCharging : done ? EvDone : plugged ? EvConnected : EvIdle;
		_evColor = NpMix(_evColor, want, (float)(1.0 - Math.Exp(-dt * 3.0)));

		float N(string key, float fallback = 0f) => online ? (_sensors.Get(key) ?? fallback) : fallback;
		float soc = Math.Clamp(McEased("ev.soc", N("external.ev.soc") / 100f, dt, 2.4), 0f, 1f);
		float power = Math.Max(0f, McEased("ev.power", charging || done ? N("external.ev.power") : 0f, dt, 3.0));
		float current = McEased("ev.current", charging || done ? N("external.ev.current") : 0f, dt, 3.0);
		float voltage = McEased("ev.voltage", N("external.ev.voltage"), dt, 3.0);
		float energy = McEased("ev.energy", N("external.ev.energy"), dt, 3.0);
		float range = McEased("ev.range", N("external.ev.range"), dt, 3.0);
		float cost = McEased("ev.cost", N("external.ev.cost"), dt, 3.0);
		float temp = McEased("ev.temp", N("external.ev.temp"), dt, 3.0);
		float left = N("external.ev.timeleft");

		_evPulse += dt;
		_evPhase += dt * (charging || done ? 0.18 + 0.9 * Math.Clamp(power / 22f, 0f, 1f) : 0.0);
		float pulse = 0.5f + 0.5f * (float)Math.Sin(_evPulse * 2.6);
		float flicker = fault ? (Math.Sin(_evPulse * 19.0) > 0.2 ? 1f : 0.45f) : 1f;

		SkiaDraw(g, new Rectangle(0, 0, _w, _h), c =>
		{
			EvBackdrop(c, pulse);
			EvVan(c, soc, charging, plugged, online, pulse, flicker);
			if (charging || (done && power > 0.2f))
			{
				EvCable(c, power);
			}
			EvLeft(c, vehicle, online ? (status.Length > 0 ? status : "Waiting") : "Waiting for charger", mode, soc, online, left, now, charging, pulse);
			EvRight(c, online, power, current, voltage, energy, range, cost, temp, charging);
		});
	}

	private static SKColor EvA(SKColor c, int a) => c.WithAlpha((byte)Math.Clamp(a, 0, 255));

	/// <summary>How tall a digit stands at this size, so units sit on the figure's baseline even when it reads "--".</summary>
	private float EvDigitH(string font, float size) => McPath("0", font, size, 0f).TightBounds.Height;

	// ---------- backdrop ----------

	private void EvBackdrop(SKCanvas c, float pulse)
	{
		using (var bg = SKShader.CreateLinearGradient(new SKPoint(0f, 0f), new SKPoint(0f, _h),
			new[] { new SKColor(4, 7, 14), new SKColor(8, 16, 32), new SKColor(5, 9, 18) }, null, SKShaderTileMode.Clamp))
		using (var p = new SKPaint { Shader = bg })
		{
			c.DrawRect(new SKRect(0f, 0f, _w, _h), p);
		}
		SkiaKit.Glow(c, 760f, 300f, 520f, 260f, EvA(_evColor, 46 + (int)(14 * pulse)), SKBlendMode.Plus);
		SkiaKit.Glow(c, 1500f, 90f, 520f, 200f, EvA(_evColor, 16), SKBlendMode.Plus);

		// a faint grid, fading toward the edges
		using var grid = new SKPaint { Color = new SKColor(255, 255, 255, 9), StrokeWidth = 1f, IsAntialias = false };
		for (int x = 0; x < _w; x += 60)
		{
			c.DrawLine(x, 0f, x, _h, grid);
		}
		for (int y = 0; y < _h; y += 60)
		{
			c.DrawLine(0f, y, _w, y, grid);
		}

		// the floor line under the van
		using var fs = SKShader.CreateLinearGradient(new SKPoint(420f, 0f), new SKPoint(1100f, 0f),
			new[] { EvA(_evColor, 0), EvA(_evColor, 150), EvA(_evColor, 0) }, null, SKShaderTileMode.Clamp);
		using var fp = new SKPaint { Shader = fs, IsAntialias = true };
		c.DrawRect(new SKRect(420f, 414f, 1100f, 416f), fp);
	}

	// ---------- the van ----------

	private static readonly SKRect EvVanBox = new(470f, 68f, 1040f, 414f);

	private void EvVan(SKCanvas c, float soc, bool charging, bool plugged, bool online, float pulse, float flicker)
	{
		SKImage? van = EvLoadVan();
		if (van == null)
		{
			return;
		}
		// fitted into the box by height, left-aligned to its edge
		float scale = EvVanBox.Height / _evVanArea.Height;
		float w = _evVanArea.Width * scale;
		var dest = new SKRect(EvVanBox.Left, EvVanBox.Top, EvVanBox.Left + w, EvVanBox.Bottom);

		// its reflection on the floor, faint and fading
		c.Save();
		c.ClipRect(new SKRect(dest.Left, dest.Bottom, dest.Right, _h));
		c.SaveLayer(null);
		c.Save();
		c.Translate(0f, dest.Bottom * 2f);
		c.Scale(1f, -1f);
		using (var rp = new SKPaint { Color = new SKColor(255, 255, 255, 60) })
		{
			c.DrawImage(van, dest, SkiaKit.Linear, rp);
		}
		c.Restore();
		using (var fade = SKShader.CreateLinearGradient(new SKPoint(0f, dest.Bottom), new SKPoint(0f, _h),
			new[] { new SKColor(0, 0, 0, 255), new SKColor(0, 0, 0, 0) }, null, SKShaderTileMode.Clamp))
		using (var fp = new SKPaint { Shader = fade, BlendMode = SKBlendMode.DstIn })
		{
			c.DrawRect(new SKRect(dest.Left, dest.Bottom, dest.Right, _h), fp);
		}
		c.Restore();
		c.Restore();

		// the whole van, dimmed and desaturated
		using (var dim = new SKPaint
		{
			ColorFilter = SKColorFilter.CreateColorMatrix(new float[]
			{
				0.22f, 0.22f, 0.06f, 0, 0,
				0.20f, 0.24f, 0.07f, 0, 0,
				0.20f, 0.24f, 0.10f, 0, 6f / 255f,
				0, 0, 0, 1, 0,
			}),
			Color = new SKColor(255, 255, 255, (byte)(online ? 255 : 150)),
		})
		{
			c.DrawImage(van, dest, SkiaKit.Linear, dim);
		}
		if (!online)
		{
			return;
		}

		// full colour up to the charge level, from the nose back, tinted a little with the status colour
		float edge = dest.Left + w * soc;
		c.Save();
		c.ClipRect(new SKRect(dest.Left - 4f, dest.Top - 4f, edge, dest.Bottom + 4f));
		using (var full = new SKPaint { Color = new SKColor(255, 255, 255, (byte)(255 * flicker)) })
		{
			c.DrawImage(van, dest, SkiaKit.Linear, full);
		}
		c.Restore();

		// the light along the charge level
		if (soc > 0.004f && soc < 0.996f)
		{
			float a = plugged ? 1f : 0.45f;
			using var line = SKShader.CreateLinearGradient(new SKPoint(edge - 26f, 0f), new SKPoint(edge, 0f),
				new[] { EvA(_evColor, 0), EvA(_evColor, (int)(90 * a)) }, null, SKShaderTileMode.Clamp);
			using var lp = new SKPaint { Shader = line, BlendMode = SKBlendMode.Plus };
			c.DrawRect(new SKRect(edge - 26f, dest.Top + 10f, edge, dest.Bottom - 8f), lp);
			using var hair = new SKPaint { Color = EvA(_evColor, (int)((170 + 60 * (charging ? pulse : 0f)) * a)), StrokeWidth = 2f, IsAntialias = true };
			c.DrawLine(edge, dest.Top + 6f, edge, dest.Bottom - 4f, hair);
			SkiaKit.Glow(c, edge, (dest.Top + dest.Bottom) / 2f, 34f, 150f, EvA(_evColor, (int)(70 * a)), SKBlendMode.Plus);
		}
	}

	// ---------- the cable ----------

	private void EvCable(SKCanvas c, float power)
	{
		var p0 = new SKPoint(250f, 482f);
		var p1 = new SKPoint(430f, 486f);
		var p2 = new SKPoint(420f, 330f);
		var p3 = new SKPoint(EvVanBox.Left + 60f, 292f);
		using var path = new SKPath();
		path.MoveTo(p0);
		path.CubicTo(p1, p2, p3);
		using (var cable = new SKPaint { Color = EvA(_evColor, 70), Style = SKPaintStyle.Stroke, StrokeWidth = 5f, IsAntialias = true, StrokeCap = SKStrokeCap.Round })
		{
			c.DrawPath(path, cable);
		}
		int n = 7 + (int)(Math.Clamp(power / 22f, 0f, 1f) * 10f);
		for (int i = 0; i < n; i++)
		{
			float u = (float)((i / (double)n + _evPhase) % 1.0);
			float v = 1f - u;
			float x = v * v * v * p0.X + 3f * v * v * u * p1.X + 3f * v * u * u * p2.X + u * u * u * p3.X;
			float y = v * v * v * p0.Y + 3f * v * v * u * p1.Y + 3f * v * u * u * p2.Y + u * u * u * p3.Y;
			float k = (float)Math.Sin(u * Math.PI);
			SkiaKit.Glow(c, x, y, 13f * k + 3f, 13f * k + 3f, EvA(_evColor, (int)(230 * k)), SKBlendMode.Plus);
		}
		// the port glowing where the cable lands
		SkiaKit.Glow(c, p3.X, p3.Y, 34f, 34f, EvA(_evColor, 150), SKBlendMode.Plus);
	}

	// ---------- left: state of charge ----------

	private void EvLeft(SKCanvas c, string vehicle, string status, string mode, float soc, bool online, float minutesLeft, DateTime now, bool charging, float pulse)
	{
		const float x = 44f;
		var white = new SKColor(255, 255, 255, 235);
		var soft = new SKColor(255, 255, 255, 120);

		McText(c, vehicle.ToUpperInvariant(), x, 40f, 20f, EvA(_evColor, 230), track: 4f, font: EvCap);

		// the status pill
		string pill = mode.Length > 0 && online ? $"{status.ToUpperInvariant()}  \u00B7  {mode.ToUpperInvariant()}" : status.ToUpperInvariant();
		SKPath pp = McPath(pill, EvCap, 17f, 2.5f);
		float pw = pp.TightBounds.Width + 52f;
		var pillBox = new SKRect(x, 78f, x + pw, 112f);
		using (var fill = new SKPaint { Color = EvA(_evColor, 40), IsAntialias = true })
		{
			c.DrawRoundRect(pillBox, 17f, 17f, fill);
		}
		using (var stroke = new SKPaint { Color = EvA(_evColor, 190), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f })
		{
			c.DrawRoundRect(pillBox, 17f, 17f, stroke);
		}
		SkiaKit.Glow(c, x + 22f, 95f, 9f, 9f, EvA(_evColor, (int)(180 + 70 * (charging ? pulse : 1f))), SKBlendMode.Plus);
		using (var dot = new SKPaint { Color = _evColor, IsAntialias = true })
		{
			c.DrawCircle(x + 22f, 95f, 4.5f, dot);
		}
		McText(c, pill, x + 38f, 87f, 17f, white, track: 2.5f, font: EvCap);

		// the big figure
		string big = online ? Math.Round(soc * 100f).ToString("0", CultureInfo.InvariantCulture) : "--";
		SKRect b = McText(c, big, x - 2f, 138f, 124f, white, font: EvThin);
		McText(c, "%", b.Right + 10f, 138f + EvDigitH(EvThin, 124f), 44f, soft, font: EvThin, bottom: true);
		McText(c, "BATTERY", x, 258f, 15f, soft, track: 4f, font: EvCap);

		// the segmented bar
		const int segs = 25;
		float sw = (400f - (segs - 1) * 4f) / segs;
		for (int i = 0; i < segs; i++)
		{
			float sx = x + i * (sw + 4f);
			float fill = Math.Clamp(soc * segs - i, 0f, 1f);
			var box = new SKRect(sx, 284f, sx + sw, 304f);
			using var track = new SKPaint { Color = new SKColor(255, 255, 255, 22), IsAntialias = true };
			c.DrawRoundRect(box, 2.5f, 2.5f, track);
			if (online && fill > 0f)
			{
				SKColor col = soc < 0.15f ? EvWarm : _evColor;
				using var seg = new SKPaint { Color = EvA(col, (int)(60 + 195 * fill)), IsAntialias = true };
				c.DrawRoundRect(box, 2.5f, 2.5f, seg);
			}
		}

		// time left and when it will be ready
		string timeLeft = !online || minutesLeft <= 0.5f ? "--" : minutesLeft >= 60f ? $"{(int)(minutesLeft / 60f)} h {(int)(minutesLeft % 60f):00} min" : $"{(int)Math.Round(minutesLeft)} min";
		string ready = !online || minutesLeft <= 0.5f ? "--:--" : now.AddMinutes(minutesLeft).ToString("HH:mm", CultureInfo.InvariantCulture);
		McText(c, "TIME LEFT", x, 330f, 14f, soft, track: 3.5f, font: EvCap);
		McText(c, timeLeft, x, 352f, 34f, white, font: EvCap);
		McText(c, "READY BY", x + 215f, 330f, 14f, soft, track: 3.5f, font: EvCap);
		McText(c, ready, x + 215f, 352f, 34f, white, font: EvCap);
	}

	// ---------- right: power and readings ----------

	private void EvRight(SKCanvas c, bool online, float power, float current, float voltage, float energy, float range, float cost, float temp, bool charging)
	{
		const float x = 1100f;
		var white = new SKColor(255, 255, 255, 235);
		var soft = new SKColor(255, 255, 255, 120);

		var card = new SKRect(x, 30f, 1880f, 226f);
		EvCard(c, card);
		McText(c, "CHARGING POWER", x + 26f, 52f, 15f, soft, track: 4f, font: EvCap);
		string pw = online ? power.ToString("0.0", CultureInfo.InvariantCulture) : "--";
		SKRect b = McText(c, pw, x + 24f, 86f, 112f, white, font: EvThin);
		McText(c, "kW", b.Right + 10f, 86f + EvDigitH(EvThin, 112f), 36f, EvA(_evColor, 230), font: EvCap, bottom: true);

		// the power's recent history
		var plot = new SKRect(x + 330f, 66f, 1856f, 202f);
		float[] h = _sensors.History("external.ev.power");
		if (online && h.Length > 1)
		{
			float top = Math.Max(22f, h.Max() * 1.05f);
			var pts = new PointF[h.Length];
			for (int i = 0; i < h.Length; i++)
			{
				pts[i] = new PointF(plot.Left + plot.Width * i / (h.Length - 1), plot.Bottom - plot.Height * Math.Clamp(h[i] / top, 0f, 1f));
			}
			using SKPath line = SkiaKit.Curve(pts);
			using var wash = new SKPath(line);
			wash.LineTo(plot.Right, plot.Bottom);
			wash.LineTo(plot.Left, plot.Bottom);
			wash.Close();
			using (var ws = SKShader.CreateLinearGradient(new SKPoint(0f, plot.Top), new SKPoint(0f, plot.Bottom),
				new[] { EvA(_evColor, 90), EvA(_evColor, 0) }, null, SKShaderTileMode.Clamp))
			using (var wp = new SKPaint { Shader = ws, IsAntialias = true })
			{
				c.DrawPath(wash, wp);
			}
			using var lp = new SKPaint { Color = EvA(_evColor, 240), Style = SKPaintStyle.Stroke, StrokeWidth = 3f, IsAntialias = true, StrokeJoin = SKStrokeJoin.Round };
			c.DrawPath(line, lp);
			PointF last = pts[^1];
			SkiaKit.Glow(c, last.X - 3f, last.Y, 14f, 14f, EvA(_evColor, 200), SKBlendMode.Plus);
		}
		using (var axis = new SKPaint { Color = new SKColor(255, 255, 255, 30), StrokeWidth = 1f })
		{
			c.DrawLine(plot.Left, plot.Bottom, plot.Right, plot.Bottom, axis);
		}
		McText(c, "LAST 2 MIN", plot.Right, 52f, 13f, soft, align: 1, track: 3f, font: EvCap);

		// the six tiles
		SKColor hot = temp >= 70f ? EvFault : temp >= 55f ? EvWarm : white;
		const float tw = 250f, th = 100f, gap = 15f;
		void Tile(int col, int row, string label, string value, string unit, SKColor valueColor)
		{
			var box = new SKRect(x + col * (tw + gap), 246f + row * (th + 14f), x + col * (tw + gap) + tw, 246f + row * (th + 14f) + th);
			EvCard(c, box);
			McText(c, label, box.Left + 20f, box.Top + 18f, 13f, soft, track: 3.5f, font: EvCap);
			SKRect vb = McText(c, online ? value : "--", box.Left + 20f, box.Top + 46f, 40f, valueColor, font: EvCap);
			McText(c, unit, vb.Right + 8f, box.Top + 46f + EvDigitH(EvCap, 40f), 18f, soft, font: EvCap, bottom: true);
		}
		CultureInfo ci = CultureInfo.InvariantCulture;
		Tile(0, 0, "ENERGY ADDED", energy.ToString("0.0", ci), "kWh", white);
		Tile(1, 0, "COST", cost.ToString("0.00", ci), "kr", white);
		Tile(2, 0, "RANGE ADDED", range.ToString("0", ci), "km", white);
		Tile(0, 1, "CURRENT", current.ToString("0.0", ci), "A", white);
		Tile(1, 1, "VOLTAGE", voltage.ToString("0", ci), "V", white);
		Tile(2, 1, "CONNECTOR", temp.ToString("0", ci), "\u00B0C", hot);
	}

	private static void EvCard(SKCanvas c, SKRect box)
	{
		using var fill = new SKPaint { Color = new SKColor(255, 255, 255, 14), IsAntialias = true };
		c.DrawRoundRect(box, 16f, 16f, fill);
		using var edge = new SKPaint { Color = new SKColor(255, 255, 255, 30), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f };
		c.DrawRoundRect(box, 16f, 16f, edge);
	}
}
