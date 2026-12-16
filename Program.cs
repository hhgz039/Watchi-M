using Velopack;

namespace WatchiM;

/// <summary>
/// Custom application entry point ensuring Velopack startup hooks execute first.
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Keep auto-apply disabled so "稍后" (defer) is preserved across restarts.
        VelopackApp.Build()
            .SetAutoApplyOnStartup(false)
            .Run();

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
