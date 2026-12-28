// Copyright © Erickson Lopez. MIT License.
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using EricksonLopez.Idempotency.Showcase.Levels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EricksonLopez.Idempotency.Showcase;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        bool runAll = args.Any(a =>
            string.Equals(a, "--all", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "-a", StringComparison.OrdinalIgnoreCase));
        bool isInteractive = !runAll &&
            !Console.IsInputRedirected &&
            args.Any(a => string.Equals(a, "--interactive", StringComparison.OrdinalIgnoreCase));

        using IHost host = Host.CreateDefaultBuilder(args)
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddConsole();
            })
            .ConfigureServices(services =>
            {
                services.AddTransient<ILevel, Level0Conceptual>();
                services.AddTransient<ILevel, Level1QuickStart>();
                services.AddTransient<ILevel, Level2Configuration>();
                services.AddTransient<ILevel, Level3RealUseCases>();
                services.AddTransient<ILevel, Level4AdvancedIntegration>();
                services.AddTransient<ILevel, Level5Processing>();
                services.AddTransient<ILevel, Level6ErrorHandling>();
                services.AddTransient<ILevel, Level7Scalability>();
                services.AddTransient<ILevel, Level8Customization>();
                services.AddTransient<ILevel, Level9Extensions>();
                services.AddTransient<ILevel, Level10EnterpriseArchitecture>();
                services.AddTransient<ILevel, Level11ApiCoverageGate>();
            })
            .Build();

        if (!Console.IsOutputRedirected)
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
        }
        Console.WriteLine("================================================================================");
        Console.WriteLine("     ERICKSONLOPEZ.IDEMPOTENCY — OFFICIAL EXECUTABLE SHOWCASE (LEVELS 00-11)    ");
        Console.WriteLine("================================================================================");
        if (!Console.IsOutputRedirected)
        {
            Console.ResetColor();
        }

        var levels = host.Services.GetServices<ILevel>().ToArray();
        int executedCount = 0;
        var totalWatch = Stopwatch.StartNew();

        try
        {
            foreach (var level in levels)
            {
                Console.WriteLine();
                if (!Console.IsOutputRedirected)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                }
                Console.WriteLine($"[LEVEL] {level.Name}");
                if (!Console.IsOutputRedirected)
                {
                    Console.ForegroundColor = ConsoleColor.DarkGray;
                }
                Console.WriteLine($"        {level.Description}");
                if (!Console.IsOutputRedirected)
                {
                    Console.ResetColor();
                }
                Console.WriteLine(new string('-', 80));

                var levelWatch = Stopwatch.StartNew();
                await level.ExecuteAsync();
                levelWatch.Stop();
                executedCount++;

                Console.WriteLine($"[DONE]  Completed in {levelWatch.ElapsedMilliseconds} ms.");

                if (isInteractive)
                {
                    if (!Console.IsOutputRedirected)
                    {
                        Console.ForegroundColor = ConsoleColor.DarkYellow;
                    }
                    Console.WriteLine("\nPress ENTER to continue to the next level...");
                    if (!Console.IsOutputRedirected)
                    {
                        Console.ResetColor();
                    }
                    Console.ReadLine();
                }
            }

            totalWatch.Stop();

            if (!Console.IsOutputRedirected)
            {
                Console.ForegroundColor = ConsoleColor.Green;
            }
            Console.WriteLine("\n================================================================================");
            Console.WriteLine($"  ALL {executedCount} SHOWCASE LEVELS (00 THROUGH 11) EXECUTED IN {totalWatch.ElapsedMilliseconds} ms!  ");
            Console.WriteLine("================================================================================");
            if (!Console.IsOutputRedirected)
            {
                Console.ResetColor();
            }

            return 0;
        }
        catch (Exception ex)
        {
            if (!Console.IsOutputRedirected)
            {
                Console.ForegroundColor = ConsoleColor.Red;
            }
            Console.Error.WriteLine($"\n[ERROR] Showcase failed at level {executedCount}: {ex}");
            if (!Console.IsOutputRedirected)
            {
                Console.ResetColor();
            }
            return 1;
        }
    }
}
