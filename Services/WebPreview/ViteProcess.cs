using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Net;
using Avalonia.Metadata;

namespace ESPWebBridge.Services.WebPreview;

internal sealed class ViteProcess
{
    string _webpageDir = "";
    int _vitePort;
    private Task<string>? _viteStandardOutput;
    private Task<string>? _viteStandardError;
    private Process? _viteProcess;
    // This lock protects ownership transfer only. Never hold it while awaiting shutdown.
    private readonly SemaphoreSlim _resourceLock = new(1, 1);

    public async Task StartAsync(string webpageDir, int vitePort, CancellationToken ct)
    {
        if (!Directory.Exists(webpageDir)) throw new InvalidDataException("Invalid webpage directry: no such directory");

        _webpageDir = webpageDir;

        if (vitePort < 1 || vitePort > 65535)
            throw new ArgumentOutOfRangeException(nameof(vitePort), "Port must be between 1 and 65535.");

        _vitePort = vitePort;

        await RunCommandAsync("node", "--version", ct);
        await RunCommandAsync("npm", "--version", ct);

        await EnsureViteProjectManifest(ct);

        ct.ThrowIfCancellationRequested();

        var viteProcess = StartViteProcess();

        try
        {
            await WaitForViteAsync(viteProcess, ct);
            await PublishViteProcessAsync(viteProcess, ct);
        }
        catch
        {
            await KillProcessAsync(viteProcess);
            viteProcess.Dispose();
            throw;
        }
    } 

    public async Task StopAsync(CancellationToken ct)
    {
        await StopProcessGracefullyAsync(await TakeViteAsync(), ct);
    }

    public async Task KillAsync() => await KillProcessAsync(await TakeViteAsync());

    private async Task RunCommandAsync(string fileName, string arguments, CancellationToken cancellationToken)
    {
        using var process = StartProcess(fileName, arguments, captureOutput: true);
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch
        {
            await KillProcessAsync(process);
            await Task.WhenAll(standardOutput, standardError);
            throw;
        }

        var output = await standardOutput;
        var error = await standardError;

        if (process.ExitCode != 0)
        {
            var diagnostic = TailNonEmptyLines(error) ?? TailNonEmptyLines(output);
            var message = $"{fileName} {arguments} failed with exit code {process.ExitCode}.";
            if (diagnostic is not null)
                message += $"{Environment.NewLine}{diagnostic}";

            throw new InvalidOperationException(message);
        }
    }

    private Process StartProcess(string fileName, string arguments, bool captureOutput = false)
    {
        if (String.IsNullOrEmpty(_webpageDir))
            throw new InvalidDataException("Webpage dir is null or empty");
        var process = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = _webpageDir,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = captureOutput,
            RedirectStandardError = captureOutput
        });

        return process ?? throw new InvalidOperationException($"Failed to start {fileName} {arguments}.");
    }

    private static async Task KillProcessAsync(Process? process)
    {
        if (process == null) return;
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process exited between HasExited and Kill.
        }

        await process.WaitForExitAsync(CancellationToken.None);
    }

    private async Task EnsureViteProjectManifest(CancellationToken cancellationToken)
    {
        if (String.IsNullOrEmpty(_webpageDir))
            throw new InvalidDataException("Webpage dir is null or empty");

        var packageJson = Path.Combine(_webpageDir, "package.json");
        string vitePackage = Path.Combine( _webpageDir, "node_modules", "vite", "package.json");
        
        // 1. Initialize npm if necessary
        if (!File.Exists(packageJson))
        {
            await RunCommandAsync("npm", "init -y", cancellationToken);
            await RunCommandAsync("npm", "pkg set private=true", cancellationToken);
        }

        // 2. Read package.json
        var manifest = JsonNode.Parse(File.ReadAllText(packageJson))
            ?? throw new InvalidOperationException("Invalid package.json");

        // 3. Ensure dev script exists
        if (manifest["scripts"]?["dev"] == null)
        {
            await RunCommandAsync("npm", "pkg set scripts.dev=vite", cancellationToken);
        }

        // 4. Ensure Vite is installed
        if (!File.Exists(vitePackage))
        {
            bool viteDeclared =
                manifest["dependencies"]?["vite"] != null ||
                manifest["devDependencies"]?["vite"] != null;

            if (!viteDeclared)
            {
                await RunCommandAsync("npm", "install --save-dev vite", cancellationToken);
            }   
        }
        await RunCommandAsync("npm", "install", cancellationToken);
    }

    private Process StartViteProcess()
    {
        if (String.IsNullOrEmpty(_webpageDir))
            throw new InvalidDataException("Webpage dir is null or empty");

        // setsid gives npm and its Vite child a dedicated process group. SIGTERM can
        // therefore stop them together, while Kill(entireProcessTree: true) remains
        // the escalation path.
        var process = Process.Start(new ProcessStartInfo
        {
            FileName = "setsid",
            WorkingDirectory = _webpageDir,
            Arguments = $"npm run dev -- --host 127.0.0.1 --port {_vitePort} --strictPort",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });

        var viteProcess = process ?? throw new InvalidOperationException("Failed to start Vite.");
        _viteStandardOutput = viteProcess.StandardOutput.ReadToEndAsync();
        _viteStandardError = viteProcess.StandardError.ReadToEndAsync();
        return viteProcess;
    }
    private async Task WaitForViteAsync(Process process, CancellationToken cancellationToken)
    {
        var exitTask = process.WaitForExitAsync(cancellationToken);

        async Task ThrowViteExitedAsync(
            Process process,
            Task exitTask)
        {
            await exitTask;

            var error = _viteStandardError is null ? "" : await _viteStandardError;
            var output = _viteStandardOutput is null ? "" : await _viteStandardOutput;
            var diagnostic = TailNonEmptyLines(error) ?? TailNonEmptyLines(output);

            throw new InvalidOperationException(
                $"Vite exited with code {process.ExitCode}." +
                (diagnostic is null ? "" : $"{Environment.NewLine}{diagnostic}"));
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (exitTask.IsCompleted)
                await ThrowViteExitedAsync(process, exitTask);

            using var client = new TcpClient();

            try
            {
                await client.ConnectAsync(
                    IPAddress.Loopback,
                    _vitePort,
                    cancellationToken).AsTask();;
                return;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                // Expected, retry in a short while
            }

            await Task.WhenAny(
                Task.Delay(100, cancellationToken),
                exitTask);
            
            if (exitTask.IsCompleted)
                await ThrowViteExitedAsync(process, exitTask);
        }
    }

    private static string? TailNonEmptyLines(string text, int count = 10)
    {
        var lines = text
        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .TakeLast(count)
        .ToArray();

        return lines.Length == 0 ? null : string.Join(Environment.NewLine, lines);
    }

    private static async Task StopProcessGracefullyAsync(Process? process, CancellationToken cancellationToken)
    {
        if (process is null)
            return;

        if (!process.HasExited && kill(-process.Id, SigTerm) != 0)
            throw new InvalidOperationException("Could not send SIGTERM to the Vite process group.");

        await process.WaitForExitAsync(cancellationToken);
    }

    private async Task PublishViteProcessAsync(Process process, CancellationToken cancellationToken)
    {
        await _resourceLock.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _viteProcess = process;
        }
        finally
        {
            _resourceLock.Release();
        }
    }

    private async Task<Process?> TakeViteAsync()
    {
        await _resourceLock.WaitAsync();
        try
        {
            var viteProcess = _viteProcess;
            _viteProcess = null;
            return viteProcess;
        }
        finally
        {
            _resourceLock.Release();
        }
    }

    private const int SigTerm = 15;

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);
}