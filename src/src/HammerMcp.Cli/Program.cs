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

          hammer-mcp-cli [--stdio] --vmf FILE [--game-dir DIR] [--mode Basic]

          --vmf FILE   work on one saved Source 1 VMF without an editor. Writes copies only. Basic is read-only.
          --game-dir   optional game folder containing gameinfo.txt, for model and material lookups with --vmf
          --stdio      MCP over stdin/stdout (default) - for clients that launch the server
          --http       Streamable HTTP on http://<bind>:<port>/mcp (a token is required beyond localhost)
          --pid N      work with the Hammer process N
          --auto       wait for a unique editor. In stdio Auto mode use editor_session to select or remember a project.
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
        string? vmf = null, gameDir = null;
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "--game-dir":
                    if (gameDir is not null || i + 1 == args.Length || string.IsNullOrWhiteSpace(args[i + 1])
                        || !File.Exists(Path.Combine(args[i + 1], "gameinfo.txt")))
                    {
                        Console.Error.WriteLine("--game-dir requires one Source 1 folder containing gameinfo.txt.");
                        return 2;
                    }
                    gameDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Next()));
                    break;
                case "--vmf":
                    if (vmf is not null || i + 1 == args.Length || !args[i + 1].EndsWith(".vmf", StringComparison.OrdinalIgnoreCase)
                        || !File.Exists(args[i + 1]))
                    {
                        Console.Error.WriteLine("--vmf requires one existing Source 1 .vmf file.");
                        return 2;
                    }
                    vmf = Path.GetFullPath(Next());
                    break;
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

        if (vmf is null && gameDir is not null)
        {
            Console.Error.WriteLine("--game-dir requires --vmf FILE.");
            return 2;
        }
        if (vmf is not null && (http || auto || pid is not null || adapter || options.Mode is not (McpMode.Auto or McpMode.Basic)))
        {
            Console.Error.WriteLine("--vmf uses stdio only. Omit --http, --auto, --pid and --adapter. Optional mode: Basic.");
            return 2;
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
            SavedVmf = vmf,
            SavedGameDirectory = gameDir,
            AttachHint = OperatingSystem.IsWindows()
                ? auto ? "--auto is waiting for a matching editor and map. Use editor_session if available, or --pid N"
                    : "start the requested Hammer, or launch hammer-mcp-cli with --auto (or --pid N)"
                : "Hammer runs on Windows; this hammer-mcp-cli instance has no Hammer to work with",
        };
        await using var connection = new CliConnection(target, log, HammerRegistry.LoadDefault(options.RegistryPath),
            options.Mode, auto, adapter, pid, allowSessions: !http);
        if (vmf is null)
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
