using System.Text;

namespace FFBWheel;

internal static class Program
{
    private static int Main(string[] args)
    {
        string settingsPath = Path.Combine(AppContext.BaseDirectory, "wheel_settings.json");
        string? portOverride = null;
        bool noHid = false;
        bool selfTest = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--settings" when i + 1 < args.Length:
                    settingsPath = Path.GetFullPath(args[++i]);
                    break;
                case "--port" when i + 1 < args.Length:
                    portOverride = args[++i];
                    break;
                case "--no-hid":
                    noHid = true;
                    break;
                case "--selftest":
                    selfTest = true;
                    break;
                case "--help":
                case "-h":
                    Console.WriteLine("FFBWheel.exe [--settings <path>] [--port <COMx|AUTO>] [--no-hid] [--selftest]");
                    return 0;
            }
        }

        if (selfTest) return SelfTest.Run();

        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        var app = new EngineApp(settingsPath, portOverride, noHid);
        return app.Run();
    }
}
