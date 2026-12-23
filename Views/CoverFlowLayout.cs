using System;

namespace PlxFlow.Views
{
    public sealed class CoverFlowCardLayout
    {
        public bool Visible { get; set; }
        public double TranslateX { get; set; }
        public double Scale { get; set; }
        public double RotationY { get; set; }
        public double ZOffset { get; set; }
        public double Opacity { get; set; }
        public int ZIndex { get; set; }
    }

    public sealed class CoverFlowFlipFrame
    {
        public bool ShowBackFace { get; set; }
        public double RotationY { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public double BackdropOpacity { get; set; }
    }

    /// <summary>Geometry of the album cover flow: where each card sits and how the selected one flips open.</summary>
    public static class CoverFlowLayout
    {
        public static CoverFlowCardLayout ComputeCoverFlowCardLayout(double relativeOffset, double cardSize)
        {
            double absD = Math.Abs(relativeOffset);
            if (absD > 4.2 || cardSize <= 0)
                return new CoverFlowCardLayout { Visible = false, Opacity = 0.0, Scale = 0.5 };

            double sign = relativeOffset > 0 ? 1.0 : (relativeOffset < 0 ? -1.0 : 0.0);
            double absClamped = Math.Min(1.0, absD);
            double extra = Math.Max(0.0, absD - 1.0);

            double centerGap = cardSize * 0.68;
            double sideStep = cardSize * 0.27;
            double tx = sign * (absD <= 1.0 ? centerGap * absD : centerGap + extra * sideStep);

            double rotY = -sign * 52.0 * absClamped;
            double scale = Math.Max(0.55, 1.0 - 0.24 * absClamped - 0.04 * extra);
            double zOff = -110.0 * absClamped - 28.0 * extra;
            double opacity = Math.Max(0.0, Math.Min(1.0, 1.0 - 0.14 * absClamped - 0.18 * extra));
            int zIdx = 100 - (int)Math.Round(absD * 15.0);

            return new CoverFlowCardLayout
            {
                Visible = true,
                TranslateX = tx,
                Scale = scale,
                RotationY = rotY,
                ZOffset = zOff,
                Opacity = opacity,
                ZIndex = zIdx
            };
        }

        public static CoverFlowFlipFrame ComputeCoverFlowFlipFrame(double progress, double cardSize, double stageW, double stageH)
        {
            double p = Math.Max(0.0, Math.Min(1.0, progress));
            double targetW = Math.Max(cardSize, Math.Min(stageW * 0.78, 520.0));
            double targetH = Math.Max(cardSize, Math.Min(stageH * 0.84, 340.0));

            if (p <= 0.5)
            {
                double t = p / 0.5;
                double ease = t * t;
                return new CoverFlowFlipFrame
                {
                    ShowBackFace = false,
                    RotationY = 90.0 * ease,
                    Width = cardSize,
                    Height = cardSize,
                    BackdropOpacity = p * 0.9
                };
            }
            else
            {
                double t = (p - 0.5) / 0.5;
                double easeOut = 1.0 - (1.0 - t) * (1.0 - t);
                return new CoverFlowFlipFrame
                {
                    ShowBackFace = true,
                    RotationY = -90.0 * (1.0 - easeOut),
                    Width = cardSize + (targetW - cardSize) * easeOut,
                    Height = cardSize + (targetH - cardSize) * easeOut,
                    BackdropOpacity = 0.45 + 0.45 * easeOut
                };
            }
        }
    }
}
