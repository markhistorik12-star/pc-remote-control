using System.Drawing;

namespace PCRemote.Agent.Tray;

/// <summary>
/// Escala uniforme por DPI. Todo el diseño se define en píxeles lógicos (96 DPI) y se
/// multiplica por el factor de pantalla, para que texto y contenedores crezcan juntos
/// y nunca se corte el texto en pantallas con escalado (125%, 150%...).
/// </summary>
internal static class UiScale
{
    public static readonly float S = Detect();

    private static float Detect()
    {
        try
        {
            using var g = Graphics.FromHwnd(IntPtr.Zero);
            var f = g.DpiX / 96f;
            return f < 1f ? 1f : f;
        }
        catch { return 1f; }
    }

    public static int P(int v) => (int)Math.Round(v * S);
    public static Rectangle R(int x, int y, int w, int h) => new(P(x), P(y), P(w), P(h));
    public static Size Sz(int w, int h) => new(P(w), P(h));

    /// <summary>Fuente en píxeles lógicos a partir de puntos (se escala con ScaleTransform).</summary>
    public static Font Font(string name, float pt, FontStyle style = FontStyle.Regular)
        => new(name, pt * 96f / 72f, style, GraphicsUnit.Pixel);

    public static void Apply(Graphics g) => g.ScaleTransform(S, S);
}
