using SqlXmlAnalyzer.Core.Diagnostics;

// Private helper protocol. No SQL, connection strings or arbitrary commands are accepted.
if (args.Length != 4 || args[0] != "watch-v1" || !int.TryParse(args[1], out int processId) ||
    !long.TryParse(args[2], out long startTicks)) return 2;
try { return ExternalCrashMonitor.Run(processId, startTicks, args[3]); }
catch (Exception exception)
{
    EmergencyLog.Write("CRASH_HELPER_FAILED");
    Console.Error.WriteLine(exception.GetType().Name);
    return 1;
}
