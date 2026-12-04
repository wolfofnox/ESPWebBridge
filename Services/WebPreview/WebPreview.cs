using System;
using System.Threading;
using System.Threading.Tasks;
using ESPWebBridge.Services.Options;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using System.IO;
using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace ESPWebBridge.Services.WebPreview;

public sealed class WebPreviewService : ManagedService
{
    public override string Name { get; protected set; } = "WebPage Preview";

    public TextOption EspAddress { get; } = new("ESP Address", true, "http://localhost:5084");
    public TextOption WebPageDir { get; } = new("WebPage Directory", true, "/home/viktorpotuznik/Documents/Coding/Projects/ESPWebBridge/Web");
    public ObservableCollection<RoutingOption> RoutingOptions { get; } = [];
    public ButtonOption AddRoutingOptionButton { get; }
    private int _routingOptionsLastOptionIndex;

    public WebPreviewService(int vitePort, int appPort)
    {
        _vitePort = vitePort;
        _appPort = appPort;
        AddRoutingOptionButton = new("Add routing option", onAddRoutingOptionClick);

        AddOption(EspAddress);
        AddOption(WebPageDir);
        _routingOptionsLastOptionIndex = 1;

        RoutingOptions.CollectionChanged += (_, e) =>
        {
            if (e.NewItems != null)
                foreach (IServiceOption option in e.NewItems)
                {
                    AddOption(option, _routingOptionsLastOptionIndex+1);
                    _routingOptionsLastOptionIndex++;
                }

            if (e.OldItems != null)
                foreach (IServiceOption option in e.OldItems)
                {
                    RemoveOption(option);
                    _routingOptionsLastOptionIndex--;
                }
        };

        // Add initial routing options
        RoutingOptions.Add(CreateRoutingOption("/api/{**catch-all}", 0));
        RoutingOptions.Add(CreateRoutingOption("{**catch-all}", 1));

        AddOption(AddRoutingOptionButton);
    }
    private WebApplication? _app;
    // This lock protects ownership transfer only. Never hold it while awaiting shutdown.
    private readonly SemaphoreSlim _resourceLock = new(1, 1);
    private int _vitePort;
    private int _appPort;
    private readonly ReverseProxy _reverseProxy = new();
    private readonly ViteProcess _viteProcess = new();

    private RoutingOption CreateRoutingOption(
        string defaultPathRegex = "",
        int defaultDestinationIdIndex = 0)
    {
        RoutingOption? option = null;

        option = new RoutingOption(
            ["esp", "vite"],
            () => RoutingOptions.Remove(option!),
            defaultPathRegex,
            defaultDestinationIdIndex);

        return option;
    }    

    private void onAddRoutingOptionClick() {RoutingOptions.Add(CreateRoutingOption());}

    protected override async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        if (_app is not null)
            throw new InvalidOperationException("WebPreview service already running.");

        try
        {
            await _viteProcess.StartAsync(WebPageDir.Value, _vitePort, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls($"http://127.0.0.1:{_appPort}");

            _reverseProxy.ConfigureServices(builder.Services, RoutingOptions, EspAddress.Value, _vitePort);

            var app = builder.Build();
            try
            {
                _reverseProxy.RegisterToApp(app);
                await app.StartAsync(cancellationToken);
                await PublishAppAsync(app, cancellationToken);
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
        }
        catch
        {
            await KillCoreAsync();
            throw;
        }
    }

    protected override async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        var app = await TakeAppAsync();
        try
        {
            await StopWebAppGracefullyAsync(app, cancellationToken);
            await _viteProcess.StopAsync(cancellationToken);
        }
        finally 
        {
            // A kill cancels this token. Do not leave resources in the hands of a
            // cancelled graceful stop; escalate before returning to ManagedService.
            if (app is not null)
                await app.DisposeAsync();
        }
    }

    protected override async Task KillCoreAsync() {
        await ForceStopAppAsync(await TakeAppAsync());
        await _viteProcess.KillAsync();
    }

    private async Task PublishAppAsync(WebApplication app, CancellationToken cancellationToken)
    {
        await _resourceLock.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _app = app;
        }
        finally
        {
            _resourceLock.Release();
        }
    }

    private async Task<WebApplication> TakeAppAsync()
    {
        await _resourceLock.WaitAsync();
        try
        {
            var app = _app;
            if (app is null)
                throw new InvalidDataException("App not runnig");
            _app = null;
            return app;
        }
        finally
        {
            _resourceLock.Release();
        }
    }

    private static async Task StopWebAppGracefullyAsync(WebApplication? app, CancellationToken cancellationToken)
    {
        if (app is null)
            return;

        await app.StopAsync(cancellationToken);
    }

    private static async Task ForceStopAppAsync(WebApplication app)
    {
        if (app is not null)
                await app.DisposeAsync();
        // force stop vite
    }
}
