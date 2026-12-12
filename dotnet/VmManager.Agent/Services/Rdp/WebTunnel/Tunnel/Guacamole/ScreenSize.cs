namespace VmManager.Agent.Services.Rdp.WebTunnel.Tunnel.Guacamole;

public readonly record struct ScreenSize(int Width, int Height, int Dpi)
{
    public static ScreenSize FromQuery(IQueryCollection query)
    {
        return new ScreenSize(
            ReadClamped(query, "width", 1280, 320, 7680),
            ReadClamped(query, "height", 800, 200, 4320),
            ReadClamped(query, "dpi", 96, 48, 384)
        );
    }

    private static int ReadClamped(
        IQueryCollection query,
        string name,
        int fallback,
        int min,
        int max
    )
    {
        if (!int.TryParse(query[name], out int value))
            return fallback;

        return Math.Clamp(value, min, max);
    }
}
