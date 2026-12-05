using System.Diagnostics;

namespace PhoneAssistant.Services;

public sealed class Vite(IWebHostEnvironment environment, IConfiguration config, ILogger<Vite> log) : IHostedService, IDisposable
{
    private Process? process;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var workingDirectory = Path.Combine(environment.ContentRootPath, "ClientApp");
        if (!Directory.Exists(Path.Combine(workingDirectory, "node_modules")))
        {
            log.LogWarning("Run npm ci and npm run generate in ClientApp to enable Vite.");
            return Task.CompletedTask;
        }

        var info = new ProcessStartInfo(OperatingSystem.IsWindows() ? "npm.cmd" : "npm", "run dev")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
        };
        info.Environment["PHONE_BACKEND"] = config["urls"]?.Split(';')[0] ?? "http://localhost:5080";
        process = Process.Start(info);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (process is { HasExited: false })
        {
            process.Kill(entireProcessTree: true);
        }

        return Task.CompletedTask;
    }

    public void Dispose() => process?.Dispose();
}
