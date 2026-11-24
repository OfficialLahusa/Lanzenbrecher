namespace SelfPlayCollector
{
    public class Program
    {
        public static int Main(string[] args)
        {
            Console.WriteLine("CettlersOfSatan Self-Play Collector");
            Console.WriteLine("===================================");

            // Policy files for a run collected before they were written: SelfPlayCollector policy-targets RUN_DIRECTORY
            if (args.Length == 2 && args[0] == "policy-targets")
            {
                try
                {
                    long positions = PolicyTargetWriter.ConvertRun(args[1], Console.Out);
                    Console.WriteLine($"Policy targets of {positions} positions written to {args[1]}");
                    return 0;
                }
                catch (Exception e) when (e is InvalidOperationException or IOException)
                {
                    Console.Error.WriteLine(e.Message);
                    return 1;
                }
            }

            // Belief-aware inputs of a run's positions, as each actor saw them: SelfPlayCollector view-features RUN_DIRECTORY
            if (args.Length == 2 && args[0] == "view-features")
            {
                try
                {
                    long positions = ViewFeatureWriter.ConvertRun(args[1], Console.Out);
                    Console.WriteLine($"View features of {positions} positions written to {args[1]}");
                    return 0;
                }
                catch (Exception e) when (e is InvalidOperationException or IOException)
                {
                    Console.Error.WriteLine(e.Message);
                    return 1;
                }
            }

            // Policy targets of recorded positions against a deep search: SelfPlayCollector target-check RUN_DIRECTORY OUTPUT [options]
            if (args.Length >= 1 && args[0] == "target-check")
            {
                TargetCheckSettings check;
                try
                {
                    check = TargetCheckSettings.Parse(args[1..]);
                }
                catch (Exception e) when (e is ArgumentException or FormatException or OverflowException)
                {
                    Console.Error.WriteLine(e.Message);
                    Console.Error.WriteLine();
                    Console.Error.WriteLine(TargetCheckSettings.Usage);
                    return 1;
                }
                try
                {
                    TargetCheck.Run(check, Console.Out);
                    return 0;
                }
                catch (Exception e) when (e is InvalidOperationException or IOException)
                {
                    Console.Error.WriteLine(e.Message);
                    if (e.InnerException != null) Console.Error.WriteLine(e.InnerException);
                    return 1;
                }
            }

            // The data of a trade evaluation head: SelfPlayCollector trade-targets RUN_DIRECTORY OUTPUT [options]
            if (args.Length >= 1 && args[0] == "trade-targets")
            {
                TradeTargetSettings targets;
                try
                {
                    targets = TradeTargetSettings.Parse(args[1..]);
                }
                catch (Exception e) when (e is ArgumentException or FormatException or OverflowException)
                {
                    Console.Error.WriteLine(e.Message);
                    Console.Error.WriteLine();
                    Console.Error.WriteLine(TradeTargetSettings.Usage);
                    return 1;
                }
                try
                {
                    TradeTargets.Run(targets, Console.Out);
                    return 0;
                }
                catch (Exception e) when (e is InvalidOperationException or IOException)
                {
                    Console.Error.WriteLine(e.Message);
                    if (e.InnerException != null) Console.Error.WriteLine(e.InnerException);
                    return 1;
                }
            }

            CommandLine commandLine;
            try
            {
                commandLine = CommandLine.Parse(args);
            }
            catch (Exception e) when (e is ArgumentException or FormatException or OverflowException)
            {
                Console.Error.WriteLine(e.Message);
                Console.Error.WriteLine();
                Console.Error.WriteLine(CommandLine.Usage);
                return 1;
            }

            if (commandLine.ShowHelp)
            {
                Console.WriteLine(CommandLine.Usage);
                return 0;
            }

            // Ctrl+C stops the run soon; the games written so far stay complete
            using CancellationTokenSource cancellation = new();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cancellation.Cancel();
            };

            try
            {
                SelfPlayResult result = new SelfPlayCollector(commandLine.Settings).Collect(cancellation.Token);
                return ExitCode(result);
            }
            catch (InvalidOperationException e)
            {
                Console.Error.WriteLine(e.Message);
                return 1;
            }
        }

        /// <summary>
        /// 0 for a run that played all its games, 2 if any game failed, 130 (as for Ctrl+C) for a cancelled run, which has
        /// fewer games than asked for and must not pass as finished
        /// </summary>
        internal static int ExitCode(SelfPlayResult result) => result.Cancelled ? 130 : result.Errors > 0 ? 2 : 0;
    }
}
