using System;
using System.Globalization;
using System.Threading.Tasks;
using GpuValet.Contracts;

namespace GpuValet.FakeService;

internal static class Program
{
    private static int Main(string[] args)
    {
        var scenario = FakeScenario.FirstRun;
        var signing = SigningRoute.LocalCertificate;
        var pipeName = Names.FakePipeName;
        var autoComplete = true;
        var stepDelayMs = 600;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--scenario" when i + 1 < args.Length:
                    if (!Enum.TryParse(args[++i], ignoreCase: true, out scenario))
                    {
                        Console.Error.WriteLine($"Unknown scenario: {args[i]}");
                        return 2;
                    }
                    break;
                case "--signing" when i + 1 < args.Length:
                    if (!Enum.TryParse(args[++i], ignoreCase: true, out signing))
                    {
                        Console.Error.WriteLine($"Unknown signing route: {args[i]}");
                        return 2;
                    }
                    break;
                case "--pipe" when i + 1 < args.Length:
                    pipeName = args[++i];
                    break;
                case "--manual":
                    autoComplete = false;
                    break;
                case "--step-ms" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out stepDelayMs) || stepDelayMs < 0)
                    {
                        Console.Error.WriteLine("Invalid --step-ms value.");
                        return 2;
                    }
                    break;
                case "--help":
                case "-h":
                    PrintUsage();
                    return 0;
                default:
                    Console.Error.WriteLine($"Unknown argument: {args[i]}");
                    PrintUsage();
                    return 2;
            }
        }

        var controller = new FakeServiceController(scenario, signing)
        {
            AutoCompleteOperations = autoComplete,
            AutoStepDelayMs = stepDelayMs,
        };

        using var server = new FakeServiceServer(pipeName, controller);
        server.Start();

        Console.WriteLine($"GpuValetFakeService listening on \\\\.\\pipe\\{server.PipeName}");
        Console.WriteLine($"Scenario: {scenario}, Signing: {signing}, AutoComplete: {autoComplete}");
        Console.WriteLine("Type 'help' for interactive commands, or 'quit' to exit.");

        RunRepl(server, controller);
        return 0;
    }

    private static void RunRepl(FakeServiceServer server, FakeServiceController controller)
    {
        while (true)
        {
            var line = Console.ReadLine();
            if (line == null) break;
            var parts = line.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;

            var cmd = parts[0].ToLowerInvariant();
            try
            {
                switch (cmd)
                {
                    case "quit":
                    case "exit":
                        return;

                    case "help":
                        Console.WriteLine("Commands: scenario <name>, state <ServiceState> [ParkedDetail], refuse <Command> <Refusal>, clear-refusals, watts <number>, charger <on|off>, driver-missing <on|off>, wakes <on|off>, drop, stop, start, update-finished, quit");
                        break;

                    case "scenario" when parts.Length >= 2 && Enum.TryParse(parts[1], true, out FakeScenario sc):
                        controller.ApplyScenario(sc);
                        Console.WriteLine($"Applied scenario {sc}.");
                        break;

                    case "state" when parts.Length >= 2 && Enum.TryParse(parts[1], true, out ServiceState st):
                        var detail = parts.Length >= 3 && Enum.TryParse(parts[2], true, out ParkedDetail pd) ? pd : ParkedDetail.None;
                        controller.UpdateStatus(s => { s.State = st; s.Parked = st == ServiceState.Parked ? detail : ParkedDetail.None; });
                        Console.WriteLine($"State set to {st} ({detail}).");
                        break;

                    case "refuse" when parts.Length >= 3 && Enum.TryParse(parts[1], true, out Command c) && Enum.TryParse(parts[2], true, out Refusal r):
                        controller.SetForcedRefusal(c, r);
                        Console.WriteLine($"Command {c} will refuse with {r}.");
                        break;

                    case "clear-refusals":
                        controller.ClearForcedRefusals();
                        Console.WriteLine("Cleared forced refusals.");
                        break;

                    case "watts" when parts.Length >= 2 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var w):
                        server.PushBatteryTick(w, onCharger: false);
                        Console.WriteLine($"Watts set to {w:0.0} W.");
                        break;

                    case "charger" when parts.Length >= 2:
                        var onAc = parts[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                        server.PushBatteryTick(onAc ? null : 12.5, onCharger: onAc);
                        Console.WriteLine($"OnCharger set to {onAc}.");
                        break;

                    case "update-finished":
                        controller.UpdateStatus(s => { s.PausedForUpdate = true; s.UpdateFinished = true; });
                        Console.WriteLine("Marked NVIDIA update finished.");
                        break;

                    case "driver-missing" when parts.Length >= 2:
                        var missing = parts[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                        controller.UpdateStatus(s => s.OriginalDriverMissing = missing);
                        Console.WriteLine($"OriginalDriverMissing set to {missing}.");
                        break;

                    case "wakes" when parts.Length >= 2:
                        var track = parts[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                        controller.HandleRequest(new Request(0, track ? Command.TrackWakes : Command.StopTrackingWakes), out _);
                        Console.WriteLine($"Wake tracking set to {track}.");
                        break;

                    case "drop":
                        server.DropAllConnections();
                        Console.WriteLine("Dropped all client connections.");
                        break;

                    case "stop":
                        server.StopAsync().GetAwaiter().GetResult();
                        Console.WriteLine("Server stopped.");
                        break;

                    case "start":
                        server.Start();
                        Console.WriteLine("Server started.");
                        break;

                    default:
                        Console.WriteLine("Unknown command. Type 'help'.");
                        break;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error: {ex.Message}");
            }
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage: GpuValetFakeService [--scenario <name>] [--signing <route>] [--pipe <name>] [--manual] [--step-ms <ms>]");
        Console.WriteLine("Scenarios: " + string.Join(", ", Enum.GetNames(typeof(FakeScenario))));
    }
}
