using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace MKei
{
    /// <summary>
    /// Every colour, font, corner radius and mascot image, loaded from a theme file before the
    /// window is built. Theme files use CSS custom-property syntax: only `--name: value;` is read,
    /// and anything a theme leaves out keeps the built-in Futaba value. The full list of variables
    /// is documented in Assets/Themes/futaba.css. Built-in themes and art are embedded in the exe.
    /// </summary>
    internal static class Theme
    {
        public static Color Window, Card, CardBorder, Divider, Sidebar, Ink, InkMuted, InkFaint,
            Sage, SageDark, SageTint, AccentInk, Good, TrackOff, Bar, BarInk;
        public static Font Title = null!, Heading = null!, Body = null!, BodySmall = null!, ButtonFont = null!;
        public static int Radius, ButtonRadius;
        public static Image? MascotApps, MascotMics;
        public static string? MascotAppsCredit, MascotMicsCredit; // shown as a tooltip on the mascot

        public static readonly string[] BuiltIn = { "Futaba", "Nocturne", "Sakura" };
        public static string ThemesFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MKei", "Themes");
        private const string SettingsKey = @"Software\MKei";
        private const int MascotMaxHeight = 360; // art is scaled once on load; the full-length PNG would be ~9 MB in memory otherwise

        static Theme() => Apply(BuiltInCss("Futaba"), baseDir: null);

        /// <summary>"builtin:Futaba", "builtin:Nocturne", or the full path of an imported .css.</summary>
        public static string Saved
        {
            get
            {
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(SettingsKey);
                    return key?.GetValue("Theme") as string ?? "builtin:Futaba";
                }
                catch { return "builtin:Futaba"; }
            }
            set
            {
                try
                {
                    using var key = Registry.CurrentUser.CreateSubKey(SettingsKey);
                    key.SetValue("Theme", value);
                }
                catch { }
            }
        }

        /// <summary>Loads the saved theme. Returns an error message if it couldn't be read (Futaba is used instead).</summary>
        public static string? LoadSaved()
        {
            string saved = Saved;
            try
            {
                if (saved.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase))
                    Apply(BuiltInCss(saved.Substring(8)), baseDir: null);
                else
                    Apply(File.ReadAllText(saved), Path.GetDirectoryName(saved));
                return null;
            }
            catch (Exception ex)
            {
                Saved = "builtin:Futaba";
                return $"The theme \"{saved}\" couldn't be loaded ({ex.Message}), so MKei is using Futaba.";
            }
        }

        /// <summary>Imported themes, as (display name, path).</summary>
        public static List<(string Name, string Path)> Imported()
        {
            try
            {
                return Directory.Exists(ThemesFolder)
                    ? Directory.GetFiles(ThemesFolder, "*.css", SearchOption.AllDirectories)
                        .Select(p => (System.IO.Path.GetFileNameWithoutExtension(p), p)).OrderBy(t => t.Item1).ToList()
                    : new();
            }
            catch { return new(); }
        }

        /// <summary>
        /// Copies a theme file, and any images it references with url("..."), into MKei's themes folder.
        /// Returns the installed path. Throws with a readable message if it isn't a usable theme.
        /// </summary>
        public static string Import(string cssPath)
        {
            if (new FileInfo(cssPath).Length > 512 * 1024)
                throw new InvalidOperationException("That file is too large to be a theme (over 512 KB).");
            string css = File.ReadAllText(cssPath);
            if (Variables(css).Count == 0)
                throw new InvalidOperationException("No theme variables were found. A theme needs lines like --paper: #FFFFEE; inside :root { }.");

            string name = Path.GetFileNameWithoutExtension(cssPath);
            string target = Path.Combine(ThemesFolder, name);
            Directory.CreateDirectory(target);
            string sourceDir = Path.GetDirectoryName(Path.GetFullPath(cssPath))!;
            foreach (Match m in Regex.Matches(css, @"url\(\s*[""']?([^""')]+)[""']?\s*\)"))
            {
                string file = m.Groups[1].Value.Trim();
                if (file.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(file) || file.Contains("..")) continue;
                string from = Path.Combine(sourceDir, file);
                if (File.Exists(from))
                {
                    string to = Path.Combine(target, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(from, to, overwrite: true);
                }
            }
            string installed = Path.Combine(target, Path.GetFileName(cssPath));
            File.Copy(cssPath, installed, overwrite: true);
            return installed;
        }

        private static string BuiltInCss(string name)
        {
            using var s = typeof(Theme).Assembly.GetManifestResourceStream($"themes/{name.ToLowerInvariant()}.css")
                ?? throw new FileNotFoundException($"No built-in theme named {name}.");
            using var r = new StreamReader(s);
            return r.ReadToEnd();
        }

        private static Dictionary<string, string> Variables(string css)
        {
            css = Regex.Replace(css, @"/\*.*?\*/", "", RegexOptions.Singleline);
            var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in Regex.Matches(css, @"--([\w-]+)\s*:\s*([^;}]+)"))
                vars[m.Groups[1].Value] = m.Groups[2].Value.Trim();
            return vars;
        }

        /// <summary>Applies a theme's variables on top of the current values. baseDir null = built-in theme (embedded art).</summary>
        private static void Apply(string css, string? baseDir)
        {
            var v = Variables(css);
            Color C(string name, Color current) => v.TryGetValue(name, out var s) && TryColor(s, out var c) ? c : current;
            int I(string name, int current) => v.TryGetValue(name, out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? Math.Clamp(n, 0, 999) : current;

            Window = C("paper", Window);
            Card = C("post", Card);
            CardBorder = Divider = C("post-edge", CardBorder);
            Sidebar = C("sidebar", Sidebar);
            Ink = C("ink", Ink);
            InkMuted = C("ink-muted", InkMuted);
            InkFaint = C("ink-faint", InkFaint);
            Sage = C("accent", Sage);
            SageDark = C("accent-dark", SageDark);
            AccentInk = C("accent-ink", AccentInk);
            SageTint = C("accent-tint", SageTint);
            Good = C("good", Good);
            TrackOff = C("track", TrackOff);
            Bar = C("bar", Bar);
            BarInk = C("bar-ink", BarInk);
            Radius = I("radius", Radius);
            ButtonRadius = I("button-radius", ButtonRadius);

            string family = v.TryGetValue("font", out var f) ? f.Trim('"', '\'', ' ') : Body?.FontFamily.Name ?? "Tahoma";
            float size = v.TryGetValue("font-size", out var fs) && float.TryParse(fs, NumberStyles.Float, CultureInfo.InvariantCulture, out float n)
                ? Math.Clamp(n, 7f, 16f) : Body?.SizeInPoints ?? 9f;
            Title = new Font(family, size + 4, FontStyle.Bold, GraphicsUnit.Point);
            Heading = new Font(family, size + 0.5f, FontStyle.Bold, GraphicsUnit.Point);
            Body = new Font(family, size, FontStyle.Regular, GraphicsUnit.Point);
            BodySmall = new Font(family, size - 1, FontStyle.Regular, GraphicsUnit.Point);
            ButtonFont = new Font(family, size, FontStyle.Bold, GraphicsUnit.Point);

            if (v.TryGetValue("mascot-apps", out var apps)) { MascotApps = LoadImage(apps, baseDir); MascotAppsCredit = null; }
            if (v.TryGetValue("mascot-apps-credit", out var appsCredit)) MascotAppsCredit = appsCredit.Trim('"', '\'', ' ');
            if (v.TryGetValue("mascot-mics", out var mics)) { MascotMics = LoadImage(mics, baseDir); MascotMicsCredit = null; }
            if (v.TryGetValue("mascot-mics-credit", out var micsCredit)) MascotMicsCredit = micsCredit.Trim('"', '\'', ' ');
        }

        private static bool TryColor(string value, out Color color)
        {
            color = Color.Empty;
            try
            {
                color = ColorTranslator.FromHtml(value.Trim());
                return !color.IsEmpty;
            }
            catch { return false; }
        }

        /// <summary>url("x.png") → image from the theme's folder (or embedded art for built-ins / "builtin:"); none → no image.</summary>
        private static Image? LoadImage(string value, string? baseDir)
        {
            var m = Regex.Match(value, @"url\(\s*[""']?([^""')]+)[""']?\s*\)");
            if (!m.Success) return null; // "none" or anything else hides the mascot
            string file = m.Groups[1].Value.Trim();
            try
            {
                Stream? s = baseDir == null || file.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase)
                    ? typeof(Theme).Assembly.GetManifestResourceStream("art/" + file.Replace("builtin:", "", StringComparison.OrdinalIgnoreCase))
                    : File.OpenRead(Path.Combine(baseDir, file));
                if (s == null) return null;
                using (s)
                using (var image = Image.FromStream(s))
                    return Shrink(image);
            }
            catch { return null; } // a missing or broken image just means no mascot
        }

        private static Image Shrink(Image image)
        {
            if (image.Height <= MascotMaxHeight) return new Bitmap(image);
            int width = image.Width * MascotMaxHeight / image.Height;
            var small = new Bitmap(width, MascotMaxHeight);
            using var g = Graphics.FromImage(small);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            // Mirror the edges while sampling; without this the outermost pixels come out half-transparent,
            // which made opaque pictures look like cut-outs (and lose their avatar frame).
            using var attributes = new System.Drawing.Imaging.ImageAttributes();
            attributes.SetWrapMode(WrapMode.TileFlipXY);
            g.DrawImage(image, new Rectangle(0, 0, width, MascotMaxHeight), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, attributes);
            return small;
        }

        public static Color Mix(Color a, Color b, double t)
        {
            int r = (int)(a.R + (b.R - a.R) * t);
            int g = (int)(a.G + (b.G - a.G) * t);
            int bl = (int)(a.B + (b.B - a.B) * t);
            return Color.FromArgb(r, g, bl);
        }

        /// <summary>Runs with <c>MKei.exe --selfcheck</c>: both built-ins parse and partial themes keep earlier values.</summary>
        internal static void SelfCheck()
        {
            foreach (var name in BuiltIn)
                System.Diagnostics.Trace.Assert(Variables(BuiltInCss(name)).Count >= 20, $"built-in {name} theme parses");
            Apply(BuiltInCss("Futaba"), null);
            System.Diagnostics.Trace.Assert(Window == ColorTranslator.FromHtml("#FFFFEE") && MascotApps != null, "Futaba colours and embedded art load");
            var shrunk = (Bitmap)MascotApps!;
            System.Diagnostics.Trace.Assert(shrunk.GetPixel(0, 0).A == 255 && shrunk.GetPixel(shrunk.Width - 1, shrunk.Height - 1).A == 255,
                "shrinking keeps an opaque picture's corners opaque (so it gets its frame)");
            Apply(":root { --paper: navy; /* --ink: #123456; */ }", null);
            System.Diagnostics.Trace.Assert(Window == Color.Navy && Ink == ColorTranslator.FromHtml("#800000"), "partial theme only overrides what it sets; comments are ignored");
            Apply(BuiltInCss("Futaba"), null);
        }
    }
}
