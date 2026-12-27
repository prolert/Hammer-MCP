using System.Runtime.Versioning;
using HammerMcp.Core.Registry;
using HammerMcp.Server;
using Microsoft.Extensions.Hosting;

namespace HammerMcp.Cli;

/// <summary>
/// hammer-mcp-cli: the MCP server without the tray app. Default: MCP over stdio (an MCP client starts it);
/// --http serves Streamable HTTP like the app. --auto waits for one unambiguous editor and follows that installation
/// after a restart. Without a Hammer (or off Windows) the server still starts and its tools say what is missing.
/// </summary>
[SupportedOSPlatform("windows")]
public static class Program
{
    private const string Usage = """
        hammer-mcp-cli - MCP server for Valve Hammer Editor, without the tray app

          hammer-mcp-cli [--stdio] [--pid N | --auto] [--adapter] [--mode Auto|Basic|Shell] [--registry FILE]
          hammer-mcp-cli --http [--port 47800] [--bind 127.0.0.1] [--token T] [--pid N | --auto] [--mode ...]

          --stdio      MCP over stdin/stdout (default) - for clients that launch the server
          --http       Streamable HTTP on http://<bind>:<port>/mcp (a token is required beyond localhost)
          --pid N      work with the Hammer process N
          --auto       wait for one Hammer with a shell channel; reconnect to the same installation after restart
          --adapter    explicitly connect/load the existing adapter for a known standalone Hammer++ build
          --mode       Auto (default: live edits where possible), Basic (read-only), Shell
          --registry   hammers.json to use instead of the built-in registry
        """;

    public static async Task<int> Main(string[] args)
    {
        var http = false;
        var options = new HammerMcpServerOptions { RegistryPath = Path.Combine(AppContext.BaseDirectory, "registry", "hammers.json") };
        int? pid = null;
        var auto = false;
        var adapter = false;
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "--stdio": http = false; break;
                case "--http": http = true; break;
                case "--port": options = options with { Port = int.Parse(Next()) }; break;
                case "--bind": options = options with { BindAddress = Next() }; break;
                case "--token": options = options with { Token = Next() }; break;
                case "--mode": options = options with { Mode = Enum.Parse<McpMode>(Next(), ignoreCase: true) }; break;
                case "--registry": options = options with { RegistryPath = Next() }; break;
                case "--pid": pid = int.Parse(Next()); break;
                case "--auto": auto = true; break;
                case "--adapter": adapter = true; break;
                case "-h" or "--help" or "/?":
                    Console.Error.WriteLine(Usage);
                    return 0;
                default:
                    Console.Error.WriteLine($"unknown argument {args[i]}\n\n{Usage}");
                    return 2;
            }
        }

        if (pid is <= 0 || (pid is not null && auto) || (adapter && pid is null && !auto))
        {
            Console.Error.WriteLine("use a positive --pid N or --auto (not both); --adapter requires one of them\n\n" + Usage);
            return 2;
        }

        var log = new ActivityLog();
        // stdout belongs to the MCP protocol in stdio mode: everything human-readable goes to stderr
        log.Line += line => Console.Error.WriteLine(line);
        var target = new HammerTarget
        {
            AttachHint = OperatingSystem.IsWindows()
                ? auto ? "--auto is waiting for one matching editor; start Hammer, or use --pid N if several are running"
                    : "start the requested Hammer, or launch hammer-mcp-cli with --auto (or --pid N)"
                : "Hammer runs on Windows; this hammer-mcp-cli instance has no Hammer to work with",
        };
        await using var connection = new CliConnection(target, log, HammerRegistry.LoadDefault(options.RegistryPath),
            options.Mode, auto, adapter, pid);
        await connection.StartAsync();

        if (http)
        {
            var app = HammerMcpHost.Build(options, target, log);
            log.Write($"MCP over HTTP at {options.Url}");
            await app.RunAsync();
        }
        else
        {
            using var host = HammerMcpHost.BuildStdio(options, target, log);
            await host.RunAsync();
        }
        return 0;
    }
}
