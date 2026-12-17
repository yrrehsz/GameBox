using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace GameBox.Services
{
    /// <summary>
    /// Generates and caches frozen, DPI-independent WPF vector DrawingImages for controller button prompts
    /// (Primary, Secondary, Info, LB, RB) exposed via Application DynamicResources so all GameCardViews
    /// and the Footer switch instantaneously with zero PNG bloat and zero per-card allocations.
    /// </summary>
    public static class ControllerButtonGlyphService
    {
        public const string KeyPrimary   = "ControllerGlyph_Primary";
        public const string KeySecondary = "ControllerGlyph_Secondary";
        public const string KeyInfo      = "ControllerGlyph_Info";
        public const string KeyLB        = "ControllerGlyph_LB";
        public const string KeyRB        = "ControllerGlyph_RB";

        // Matching original GameBox dark badge palette (Theme.Dark / Theme.Light)
        private static readonly Color BadgeBgColor     = Color.FromArgb(0xEB, 0x14, 0x14, 0x14);
        private static readonly Color XboxGreenColor   = Color.FromArgb(0xFF, 0x5B, 0xE3, 0x74); // A
        private static readonly Color XboxBlueColor    = Color.FromArgb(0xFF, 0x42, 0xBE, 0xFF); // X
        private static readonly Color XboxYellowColor  = Color.FromArgb(0xFF, 0xFF, 0xD1, 0x47); // Y
        private static readonly Color CrispWhiteColor  = Color.FromArgb(0xFF, 0xF5, 0xF5, 0xF5);

        private static readonly Typeface BoldLabelTypeface = new(
            new FontFamily("Segoe UI"),
            FontStyles.Normal,
            FontWeights.Bold,
            FontStretches.Normal);

        private enum PlayStationShape { Cross, Square, Triangle, Circle }

        private sealed record GlyphSet(
            ImageSource Primary,
            ImageSource Secondary,
            ImageSource Info,
            ImageSource LB,
            ImageSource RB);

        private static readonly Dictionary<ControllerType, GlyphSet> _cache = new();
        private static ControllerType _activeFamily = ControllerType.None;

        /// <summary>
        /// Normalizes any ControllerType to one of the 3 supported glyph families (Xbox, PlayStation, Nintendo).
        /// </summary>
        public static ControllerType NormalizeFamily(ControllerType type) => type switch
        {
            ControllerType.PlayStation => ControllerType.PlayStation,
            ControllerType.Nintendo    => ControllerType.Nintendo,
            _                          => ControllerType.Xbox
        };

        /// <summary>
        /// Applies the vector button glyph set for the given controller family into Application.Current.Resources.
        /// Safe to call from any thread; no-ops if the normalized family is already active.
        /// </summary>
        public static void ApplyControllerFamily(ControllerType type)
        {
            ControllerType family = NormalizeFamily(type);
            if (family == _activeFamily) return;

            void ApplyOnUi()
            {
                if (family == _activeFamily) return;
                var app = Application.Current;
                if (app == null) return;

                GlyphSet set = GetOrCreateSet(family);
                app.Resources[KeyPrimary]   = set.Primary;
                app.Resources[KeySecondary] = set.Secondary;
                app.Resources[KeyInfo]      = set.Info;
                app.Resources[KeyLB]        = set.LB;
                app.Resources[KeyRB]        = set.RB;
                _activeFamily = family;
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted) return;

            if (dispatcher.CheckAccess()) ApplyOnUi();
            else dispatcher.BeginInvoke(ApplyOnUi);
        }

        private static GlyphSet GetOrCreateSet(ControllerType family)
        {
            if (_cache.TryGetValue(family, out GlyphSet? existing))
                return existing;

            GlyphSet created = family switch
            {
                // DualSense: crisp white PlayStation geometric symbols on dark circular badges + L1/R1 pills
                ControllerType.PlayStation => new GlyphSet(
                    Primary:   CreatePlayStationBadge(PlayStationShape.Cross),
                    Secondary: CreatePlayStationBadge(PlayStationShape.Square),
                    Info:      CreatePlayStationBadge(PlayStationShape.Triangle),
                    LB:        CreateBumperPillBadge("L1", width: 25),
                    RB:        CreateBumperPillBadge("R1", width: 25)),

                // Switch Pro Controller: same circular badge geometry as Xbox, crisp white with Nintendo layout (B/Y/X, L/R)
                ControllerType.Nintendo => new GlyphSet(
                    Primary:   CreateCircleLetterBadge("B", CrispWhiteColor),
                    Secondary: CreateCircleLetterBadge("Y", CrispWhiteColor),
                    Info:      CreateCircleLetterBadge("X", CrispWhiteColor),
                    LB:        CreateBumperPillBadge("L", width: 22),
                    RB:        CreateBumperPillBadge("R", width: 22)),

                // Xbox / Generic: original colored circular badges (green A, blue X, yellow Y) + LB/RB pills
                _ => new GlyphSet(
                    Primary:   CreateCircleLetterBadge("A", XboxGreenColor),
                    Secondary: CreateCircleLetterBadge("X", XboxBlueColor),
                    Info:      CreateCircleLetterBadge("Y", XboxYellowColor),
                    LB:        CreateBumperPillBadge("LB", width: 26),
                    RB:        CreateBumperPillBadge("RB", width: 26))
            };

            _cache[family] = created;
            return created;
        }

        private static DrawingImage CreateCircleLetterBadge(string letter, Color accentColor)
        {
            const double size = 18.0;
            var group = new DrawingGroup();

            // Fixed 18x18 canvas bounds so the circle never shifts or clips
            group.Children.Add(new GeometryDrawing(
                Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, size, size))));

            var bgBrush = CreateFrozenBrush(BadgeBgColor);
            var accentBrush = CreateFrozenBrush(accentColor);
            var ringPen = CreateFrozenPen(accentBrush, 1.3);

            group.Children.Add(new GeometryDrawing(
                bgBrush, ringPen, new EllipseGeometry(new Point(9, 9), 8.2, 8.2)));

            var ft = new FormattedText(
                letter,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                BoldLabelTypeface,
                9.5,
                accentBrush,
                1.0);

            var textOrigin = new Point((size - ft.Width) / 2.0, (size - ft.Height) / 2.0 - 0.25);
            Geometry textGeo = ft.BuildGeometry(textOrigin);
            group.Children.Add(new GeometryDrawing(accentBrush, null, textGeo));

            group.Freeze();
            var image = new DrawingImage(group);
            image.Freeze();
            return image;
        }

        private static DrawingImage CreatePlayStationBadge(PlayStationShape shape)
        {
            const double size = 18.0;
            var group = new DrawingGroup();

            group.Children.Add(new GeometryDrawing(
                Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, size, size))));

            var bgBrush = CreateFrozenBrush(BadgeBgColor);
            var whiteBrush = CreateFrozenBrush(CrispWhiteColor);
            var ringPen = CreateFrozenPen(whiteBrush, 1.3);

            group.Children.Add(new GeometryDrawing(
                bgBrush, ringPen, new EllipseGeometry(new Point(9, 9), 8.2, 8.2)));

            switch (shape)
            {
                case PlayStationShape.Cross:
                {
                    var geo = new StreamGeometry();
                    using (var ctx = geo.Open())
                    {
                        ctx.BeginFigure(new Point(6.1, 6.1), isFilled: false, isClosed: false);
                        ctx.LineTo(new Point(11.9, 11.9), isStroked: true, isSmoothJoin: false);
                        ctx.BeginFigure(new Point(11.9, 6.1), isFilled: false, isClosed: false);
                        ctx.LineTo(new Point(6.1, 11.9), isStroked: true, isSmoothJoin: false);
                    }
                    geo.Freeze();
                    var pen = CreateFrozenPen(whiteBrush, 1.55, PenLineCap.Round, PenLineJoin.Round);
                    group.Children.Add(new GeometryDrawing(null, pen, geo));
                    break;
                }

                case PlayStationShape.Square:
                {
                    var rect = new RectangleGeometry(new Rect(6.1, 6.1, 5.8, 5.8));
                    rect.Freeze();
                    var pen = CreateFrozenPen(whiteBrush, 1.45, PenLineCap.Flat, PenLineJoin.Miter);
                    group.Children.Add(new GeometryDrawing(null, pen, rect));
                    break;
                }

                case PlayStationShape.Triangle:
                {
                    var geo = new StreamGeometry();
                    using (var ctx = geo.Open())
                    {
                        // Optically centered equilateral triangle inside 18x18 circle
                        ctx.BeginFigure(new Point(9.0, 5.4), isFilled: false, isClosed: true);
                        ctx.LineTo(new Point(12.35, 11.35), isStroked: true, isSmoothJoin: false);
                        ctx.LineTo(new Point(5.65, 11.35), isStroked: true, isSmoothJoin: false);
                    }
                    geo.Freeze();
                    var pen = CreateFrozenPen(whiteBrush, 1.45, PenLineCap.Round, PenLineJoin.Round);
                    group.Children.Add(new GeometryDrawing(null, pen, geo));
                    break;
                }

                case PlayStationShape.Circle:
                {
                    var circle = new EllipseGeometry(new Point(9, 9), 3.3, 3.3);
                    circle.Freeze();
                    var pen = CreateFrozenPen(whiteBrush, 1.45);
                    group.Children.Add(new GeometryDrawing(null, pen, circle));
                    break;
                }
            }

            group.Freeze();
            var image = new DrawingImage(group);
            image.Freeze();
            return image;
        }

        private static DrawingImage CreateBumperPillBadge(string label, double width)
        {
            const double height = 18.0;
            var group = new DrawingGroup();

            group.Children.Add(new GeometryDrawing(
                Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, width, height))));

            var bgBrush = CreateFrozenBrush(BadgeBgColor);
            var whiteBrush = CreateFrozenBrush(CrispWhiteColor);

            var pill = new RectangleGeometry(new Rect(0.5, 0.8, width - 1.0, height - 1.6), 5.0, 5.0);
            pill.Freeze();
            group.Children.Add(new GeometryDrawing(bgBrush, null, pill));

            var ft = new FormattedText(
                label,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                BoldLabelTypeface,
                9.0,
                whiteBrush,
                1.0);

            var textOrigin = new Point((width - ft.Width) / 2.0, (height - ft.Height) / 2.0 - 0.2);
            Geometry textGeo = ft.BuildGeometry(textOrigin);
            group.Children.Add(new GeometryDrawing(whiteBrush, null, textGeo));

            group.Freeze();
            var image = new DrawingImage(group);
            image.Freeze();
            return image;
        }

        private static SolidColorBrush CreateFrozenBrush(Color color)
        {
            var b = new SolidColorBrush(color);
            b.Freeze();
            return b;
        }

        private static Pen CreateFrozenPen(
            Brush brush,
            double thickness,
            PenLineCap cap = PenLineCap.Flat,
            PenLineJoin join = PenLineJoin.Miter)
        {
            var p = new Pen(brush, thickness)
            {
                StartLineCap = cap,
                EndLineCap = cap,
                LineJoin = join
            };
            p.Freeze();
            return p;
        }
    }
}
