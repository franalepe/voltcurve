using VoltCurve.Cli;

VoltCurve.Optimization.AppDataFolder.MigrateLegacy();
return await CommandLine.RunAsync(args);
