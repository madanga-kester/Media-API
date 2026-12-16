using SkiaSharp;

namespace Media.Infrastructure;

internal static class BlurHashEncoder
{
    private const string Characters = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz#$%*+,-.:;=?@[]^_{|}~";

    public static string Encode(SKBitmap bitmap, int componentsX = 4, int componentsY = 3)
    {
        if (bitmap.Width < 1 || bitmap.Height < 1) throw new ArgumentOutOfRangeException(nameof(bitmap));
        if (componentsX is < 1 or > 9) throw new ArgumentOutOfRangeException(nameof(componentsX));
        if (componentsY is < 1 or > 9) throw new ArgumentOutOfRangeException(nameof(componentsY));
        var factors = new (double R, double G, double B)[componentsX * componentsY];
        for (var y = 0; y < componentsY; y++) for (var x = 0; x < componentsX; x++)
        {
            double r = 0, g = 0, b = 0;
            var sampleWidth = Math.Min(32, bitmap.Width);
            var sampleHeight = Math.Min(32, bitmap.Height);
            for (var sy = 0; sy < sampleHeight; sy++) for (var sx = 0; sx < sampleWidth; sx++)
            {
                var px = Math.Min(bitmap.Width - 1, (int)((sx + 0.5) * bitmap.Width / sampleWidth));
                var py = Math.Min(bitmap.Height - 1, (int)((sy + 0.5) * bitmap.Height / sampleHeight));
                var weight = Math.Cos(Math.PI * x * (px + 0.5) / bitmap.Width) * Math.Cos(Math.PI * y * (py + 0.5) / bitmap.Height);
                var c = bitmap.GetPixel(px, py); r += SrgbToLinear(c.Red) * weight; g += SrgbToLinear(c.Green) * weight; b += SrgbToLinear(c.Blue) * weight;
            }
            var norm = (x == 0 && y == 0 ? 1d : 2d) / (sampleWidth * sampleHeight);
            factors[y * componentsX + x] = (r * norm, g * norm, b * norm);
        }
        var maximum = factors.Skip(1).SelectMany(f => new[] { Math.Abs(f.R), Math.Abs(f.G), Math.Abs(f.B) }).DefaultIfEmpty(0).Max();
        var quantMaximum = Math.Clamp((int)Math.Floor(maximum * 166 - 0.5), 0, 82);
        var actualMaximum = (quantMaximum + 1) / 166d;
        var output = new System.Text.StringBuilder();
        AppendBase83(output, (componentsX - 1) + (componentsY - 1) * 9, 1);
        AppendBase83(output, quantMaximum, 1);
        AppendBase83(output, EncodeDc(factors[0]), 4);
        for (var i = 1; i < factors.Length; i++) AppendBase83(output, EncodeAc(factors[i], actualMaximum), 2);
        return output.ToString();
    }

    private static double SrgbToLinear(byte value) { var v = value / 255d; return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
    private static int LinearToSrgb(double value) { var v = Math.Clamp(value, 0, 1); return (int)Math.Round((v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055) * 255); }
    private static int EncodeDc((double R, double G, double B) c) => (LinearToSrgb(c.R) << 16) + (LinearToSrgb(c.G) << 8) + LinearToSrgb(c.B);
    private static int EncodeAc((double R, double G, double B) c, double maximum)
    {
        int Q(double v) => Math.Clamp((int)Math.Floor(Math.Sign(v) * Math.Sqrt(Math.Abs(v) / maximum) * 9 + 9.5), 0, 18);
        return Q(c.R) * 19 * 19 + Q(c.G) * 19 + Q(c.B);
    }
    private static void AppendBase83(System.Text.StringBuilder output, int value, int count)
    {
        for (var i = count - 1; i >= 0; i--) output.Append(Characters[(value / (int)Math.Pow(83, i)) % 83]);
    }
}
