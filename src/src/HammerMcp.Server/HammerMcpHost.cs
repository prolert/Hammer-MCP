using System.Reflection;
using System.Runtime.Versioning;
using HammerMcp.Core.Maps;
using HammerMcp.Core.Registry;
using HammerMcp.Server.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace HammerMcp.Server;

/// <summary>Builds the MCP server: HTTP (the tray app) or stdio (hammer-mcp-cli, MCP clients that launch the server).</summary>
[SupportedOSPlatform("windows")]
public static class HammerMcpHost
{
    private sealed class SpatialLifetime(SpatialTools spatial) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => spatial.DisposeAsync().AsTask();
    }

    /// <summary>Services and tools shared by every transport; the caller adds the transport.</summary>
    public static IMcpServerBuilder AddServices(IServiceCollection services, HammerMcpServerOptions options, HammerTarget target, ActivityLog log)
    {
        services.AddSingleton(options);
        services.AddSingleton(target);
        services.AddSingleton(log);
        services.AddSingleton<EditJournal>();
        var registry = HammerRegistry.LoadDefault(options.RegistryPath);
        var gameData = new GameData(target, registry);
        services.AddSingleton(registry);
        services.AddSingleton(gameData);
        services.AddSingleton<CompileTools>();
        // Use the instance overload for tools whose state spans MCP requests.

        var mcp = services
            .AddMcpServer(mcp =>
            {
                var assembly = typeof(HammerMcpHost).Assembly;
                var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
                mcp.ServerInfo = new() { Name = "hammer-mcp", Version = version ?? assembly.GetName().Version?.ToString(3) ?? "0" };
                mcp.ServerInstructions = target.SavedVmf is null ? AgentInstructions.Text :
                    "One saved Source 1 VMF. No running editor is needed. Ignore autosaves. Start with hammer_status, " +
                    "map_summary and terrain_inspect. Preview with terrain_preview. " +
                    (options.Mode == McpMode.Basic ? "Read-only." :
                    "Use liveScene=false on spatial tools. Preview workshop and asset changes before creating a copy. " +
                    "Use each new token for the next stroke, validate, then terrain_apply to write a new copy. " +
                    "The original remains the input until the server restarts with a different --vmf.");
            })
            .WithRequestFilters(filters => filters.AddCallToolFilter(next => async (request, cancellationToken) =>
            {
                using var operation = target.TryBeginOperation(request.Params?.Name);
                if (operation == null)
                    return new ModelContextProtocol.Protocol.CallToolResult
                    {
                        IsError = true,
                        Content = [new ModelContextProtocol.Protocol.TextContentBlock { Text = "Hammer is busy with another operation. Retry once it completes." }]
                    };
                return await next(request, cancellationToken);
            }));

        if (target.Sessions is { } sessions) mcp.WithTools(new EditorSessionTools(sessions));
        mcp.WithTools(new MapMemoryTools(target) { AllowWrites = options.AllowsShell });
        var actions = new MapActionTools(target) { AllowWrites = options.AllowsShell };
        if (options.AllowsShell) mcp.WithTools(actions);
        else mcp.WithTools(new[] { McpServerTool.Create(actions.Read) });
        var brushes = new BrushTools(target, log);
        var terrain = new TerrainTools(target, brushes, registry, gameData, log);
        if (options.AllowsShell && target.SavedVmf == null)
        {
            brushes.SceneReader = terrain;
            mcp.WithTools(new LiveSceneTools(terrain));
        }
        var scene = new SceneTools(target, gameData, options.AllowsShell ? terrain : null);
        mcp.WithTools(scene).WithTools(new SceneReviewTools(target, gameData, scene))
            .WithTools(new PlayerRouteTools(target));
        var live = options.AllowsShell && target.SavedVmf == null ? terrain : null;
        mcp.WithTools(new MapWorksetTools(target, live) { AllowWrites = options.AllowsShell });
        var spatial = new SpatialTools(target, live);
        services.AddSingleton<IHostedService>(new SpatialLifetime(spatial));
        if (live != null && options.AllowsLiveEdits) mcp.WithTools(spatial);
        else mcp.WithTools(typeof(SpatialTools).GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() != null && m.Name != nameof(SpatialTools.Updates))
            .Select(m => McpServerTool.Create(m, spatial)));
        mcp.WithTools(new PlaytestTools(target, gameData));
        void RegisterWorkshop<T>(T instance) where T : class
        {
            if (options.AllowsShell) mcp.WithTools(instance);
            else mcp.WithTools(typeof(T).GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is { ReadOnly: true })
                .Select(m => McpServerTool.Create(m, instance)));
        }
        RegisterWorkshop(new MaterialWorkshopTools(target, gameData));
        var collisions = new ModelCollisionTools(target, gameData, live);
        RegisterWorkshop(collisions);
        RegisterWorkshop(new BrushGeometryTools(target));
        RegisterWorkshop(new PrefabTools(target));
        RegisterWorkshop(new EntityIoTools(target, live));
        if (options.AllowsShell) mcp.WithTools(new ProceduralTools(target));
        if (live != null && options.AllowsLiveEdits)
        {
            if (options.Mode == McpMode.Auto)
                mcp.WithTools(new AdapterRefreshTools(target)).WithTools(new PlaytestLiveTools(target, gameData));
            mcp.WithTools(new NativeWorkshopTools(terrain))
                .WithTools(new ToolsPlusTools(target, gameData))
                .WithTools(new NativeVisgroupTools(terrain))
                .WithTools(new VisgroupMembershipTools(terrain))
                .WithTools(new EditorDocumentTools(target))
                .WithTools(new ModelPickLiveTools(target, gameData, terrain))
                .WithTools(new AutoClipLiveTools(collisions))
                .WithTools(new MaterialLiveTools(terrain))
                .WithTools(new ManualVisgroupTools(terrain))
                .WithTools(new PrefabComplexLiveTools(target, terrain))
                .WithTools(new PrefabLiveTools(target, terrain));
        }
        var placement = new PlacementTools(target, gameData);
        if (options.AllowsShell)
            mcp.WithTools(placement);
        else
            mcp.WithTools(new[] { McpServerTool.Create(placement.DetectFloating) });

        if (target.SavedVmf is not null)
        {
            // Keep the advertised API usable without a process, game config, adapter or editor permissions.
            var status = new StatusTools(registry, target, options, log);
            var map = new MapTools(target, gameData);
            mcp.WithTools(new[]
            {
                McpServerTool.Create(status.Status), McpServerTool.Create(status.MapSummary), McpServerTool.Create(status.ListEntities),
                McpServerTool.Create(map.GetEntity), McpServerTool.Create(map.GetEntities), McpServerTool.Create(map.FindIo),
                McpServerTool.Create(map.CheckBrushOverlaps), McpServerTool.Create(map.CheckCubemaps)
            });
            if (target.SavedGameDirectory is not null)
            {
                var assets = new CompileTools(target, gameData);
                mcp.WithTools(new[] { McpServerTool.Create(map.GameConfigs), McpServerTool.Create(map.CheckModelClipping),
                    McpServerTool.Create(assets.CheckAssets), McpServerTool.Create(assets.FindAssets) });
            }
            if (options.Mode == McpMode.Basic)
                return mcp.WithTools(new[]
                {
                    McpServerTool.Create(terrain.Inspect), McpServerTool.Create(terrain.Neighbors), McpServerTool.Create(terrain.Gaps),
                    McpServerTool.Create(terrain.Validate), McpServerTool.Create(terrain.Preview), McpServerTool.Create(terrain.PickVertex)
                });
            var fileTools = typeof(TerrainTools).GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() != null &&
                    m.Name is not (nameof(TerrainTools.Live) or nameof(TerrainTools.Watch) or nameof(TerrainTools.CommitBatch)))
                .Select(m => McpServerTool.Create(m, terrain));
            return mcp.WithTools(fileTools);
        }

        mcp.WithTools(new VisionTools(target, options.AllowsShell ? terrain : null))
            .WithTools<StatusTools>()
            .WithTools<LiveTools>()
            .WithTools<MapTools>();
        if (options.Mode != McpMode.Advanced)
            mcp.WithTools<ViewportTools>().WithTools(new ViewportLiveTools(target, scene));
        if (options.AllowsLiveEdits)
            mcp.WithTools<EntityTools>().WithTools<MenuTools>().WithTools<RunCompileTools>();
        if (options.AllowsShell)
        {
            mcp.WithTools(brushes).WithTools(terrain);
        }
        mcp.WithTools<CompileTools>().WithTools<Source2Tools>();
        return mcp;
    }

    /// <summary>
    /// MCP over stdin / stdout for clients that start the server themselves. Logs go to stderr - stdout is the protocol.
    /// </summary>
    public static IHost BuildStdio(HammerMcpServerOptions options, HammerTarget target, ActivityLog log)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        AddServices(builder.Services, options, target, log).WithStdioServerTransport();
        return builder.Build();
    }

    public static WebApplication Build(HammerMcpServerOptions options, HammerTarget target, ActivityLog log)
    {
        if (!options.IsLoopback && string.IsNullOrEmpty(options.Token))
            throw new InvalidOperationException("a security token is required when listening beyond localhost");

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://{options.BindAddress}:{options.Port}");

        AddServices(builder.Services, options, target, log).WithHttpTransport();

        var app = builder.Build();
        if (!string.IsNullOrEmpty(options.Token))
            app.Use(async (context, next) =>
            {
                if (context.Request.Headers.Authorization.ToString() != $"Bearer {options.Token}")
                {
                    log.Write($"rejected request from {context.Connection.RemoteIpAddress}: bad or missing token");
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                await next(context);
            });
        app.MapMcp(options.Path);
        return app;
    }
}
