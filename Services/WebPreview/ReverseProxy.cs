using System.Collections.Generic;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy.Configuration;
using System.Linq;
using System;

namespace ESPWebBridge.Services.WebPreview;

internal sealed class ReverseProxy
{
    private InMemoryConfigProvider? _proxyConfig;

    private RouteConfig[] CreateRoutes(IEnumerable<RoutingOption> options)
    {
        return options.Select((routing, index) => new RouteConfig
        {
            RouteId = $"route-{index}",
            ClusterId = routing.Destination.Value,
            Match = new RouteMatch
            {
                Path = routing.PathRegex.Value,
                Methods = string.Equals(routing.Method.Value, "any", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : [routing.Method.Value]
            }
        }).ToArray();
    }
    
    public void ConfigureServices(IServiceCollection services,
                                  IEnumerable<RoutingOption> routeOptions,
                                  string espAdress,
                                  int vitePort)
    {
        if (!Uri.TryCreate(espAdress, UriKind.Absolute, out var uri) ||
        !(uri?.Scheme == Uri.UriSchemeHttp || uri?.Scheme == Uri.UriSchemeHttps))
            throw new ArgumentException("Invalid ESP address");

        var routes = CreateRoutes(routeOptions);
        var clusters = new[]
        {
            new ClusterConfig
            {
                ClusterId = "esp",
                Destinations = new Dictionary<string, DestinationConfig>
                {
                    ["esp-device"] = new DestinationConfig
                    {
                        Address = espAdress
                    }
                }
            },
            new ClusterConfig
            {
                ClusterId = "vite",
                Destinations = new Dictionary<string, DestinationConfig>
                {
                    ["vite-server"] = new DestinationConfig
                    {
                        Address = $"http://localhost:{vitePort}"
                    }
                }
            }
        };

        services.AddReverseProxy()
                .LoadFromMemory(routes, clusters);
    }

    public void RegisterToApp(WebApplication app)
    {
        app.MapReverseProxy();

        _proxyConfig = app.Services.GetRequiredService<InMemoryConfigProvider>();
    }

    public void UpdateVitePort(int vitePort)
    {
        if (_proxyConfig is null)
            throw new InvalidOperationException("Reverse proxy has not been registered to the application.");
        
        var config = _proxyConfig.GetConfig();  
        
        var espCluster =
            config.Clusters.SingleOrDefault(c => c.ClusterId == "esp")
            ?? throw new InvalidOperationException("ESP Cluster not found");
        var viteCluster = new ClusterConfig
            {
                ClusterId = "vite",
                Destinations = new Dictionary<string, DestinationConfig>
                {
                    ["vite-server"] = new DestinationConfig
                    {
                        Address = $"http://localhost:{vitePort}"
                    }
                }
            };
        ClusterConfig[] clusters = [espCluster, viteCluster];

        _proxyConfig.Update(config.Routes, clusters);
    }

    public void UpdateEspAddress(string espAdress)
    {
        if (!Uri.TryCreate(espAdress, UriKind.Absolute, out var uri) ||
        !(uri?.Scheme == Uri.UriSchemeHttp || uri?.Scheme == Uri.UriSchemeHttps))
            throw new ArgumentException("Invalid ESP address");
            
        if (_proxyConfig is null)
            throw new InvalidOperationException("Reverse proxy has not been registered to the application.");
        
        var config = _proxyConfig.GetConfig();  
        
        var viteCluster =
            config.Clusters.SingleOrDefault(c => c.ClusterId == "vite")
            ?? throw new InvalidOperationException("ESP Cluster not found");
        var espCluster = new ClusterConfig
            {
                ClusterId = "esp",
                Destinations = new Dictionary<string, DestinationConfig>
                {
                    ["esp-device"] = new DestinationConfig
                    {
                        Address = espAdress
                    }
                }
            };
        ClusterConfig[] clusters = [espCluster, viteCluster];

        _proxyConfig.Update(config.Routes, clusters);
    }

    public void UpdateRoutes(IEnumerable<RoutingOption> routeOptions)
    {
        if (_proxyConfig is null)
            throw new InvalidOperationException("Reverse proxy has not been registered to the application.");
        
        var config = _proxyConfig.GetConfig();  

        var routes = CreateRoutes(routeOptions);

        _proxyConfig.Update(routes, config.Clusters);
    }
};