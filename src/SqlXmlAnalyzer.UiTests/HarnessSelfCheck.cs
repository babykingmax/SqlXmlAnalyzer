using System.Runtime.InteropServices;

namespace SqlXmlAnalyzer.UiTests;

// Explicit harness-only CLI modes. No application launch, fixture or UI interaction.
public static class HarnessSelfCheck
{
    public static int Run(string mode, EvidenceBundle evidence, Options? options = null)
    {
        switch (mode)
        {
            case "step-hang":
                using (StepDeadline.Begin(evidence, options?.StepTimeoutSeconds ?? 1, "SelfCheck.SynchronousHang"))
                    Thread.Sleep(Timeout.Infinite);
                throw new InvalidOperationException("Step hang unexpectedly returned");
            case "desktop-preflight":
                var desktop = NativeDesktop.ObserveEnvironment();
                evidence.Write("desktop-preflight.json", new { Environment = desktop,
                    Executor = new { Path = Environment.ProcessPath, AssemblySHA256 = EvidenceBundle.Hash(typeof(HarnessSelfCheck).Assembly.Location) },
                    BusinessApplicationStarted = false, InputSent = false, CaptureExecuted = false,
                    Outcome = (bool)desktop["NativeInputPreflightReady"]! ? "PASS" : "BLOCKED" });
                bool ready = (bool)desktop["NativeInputPreflightReady"]!;
                evidence.Add("SelfCheck", ready ? "PASS" : "BLOCKED", ready ? "NONE" : "ENVIRONMENT",
                    "WTS Active, accessible normal input desktop equals current desktop, GetCursorPos succeeds",
                    System.Text.Json.JsonSerializer.Serialize(desktop["UnmetConditions"]), 0, "desktop-preflight.json");
                return evidence.Finish();
            case "prepare-fixtures":
                NativeFixtures.Prepare(options?.FixtureSet ?? throw new ArgumentException("--fixtures <repository> required"),
                    options?.EvidencePath ?? throw new ArgumentException("--evidence <new fixture directory> required"));
                evidence.Add("SelfCheck", "PASS", "NONE", "Independent synthetic fixture authoring; no UI application launched", "Fixture manifest written and original sources preserved");
                return evidence.Finish();
            case "logs":
            case "log-failure":
                if (mode == "log-failure")
                {
                    Logger.Shutdown();
                    string deniedSink = Path.Combine(evidence.DirectoryPath, "sink-is-directory");
                    Directory.CreateDirectory(deniedSink);
                    Logger.Initialize(customLogFilePath: deniedSink);
                }
                foreach (var level in new[] { LogLevel.Debug, LogLevel.Warning, LogLevel.Error, LogLevel.Critical })
                    HarnessLog.Event(level, "SELF_CHECK_" + level.ToString().ToUpperInvariant(), "Synthetic severity check");
                var error = new IOException("Synthetic duplicate");
                HarnessLog.ErrorOnce(error, "SELF_CHECK_ONCE");
                HarnessLog.ErrorOnce(error, "SELF_CHECK_ONCE");
                Logger.Flush();
                evidence.Add("SelfCheck", "PASS", "NONE", "Severity output and duplicate are externally verified", mode);
                return evidence.Finish();
            case "handled":
                var failure = new ProbeIssue("FAIL", "HARNESS_DEFECT", "Synthetic normal assertion failure");
                HarnessLog.ErrorOnce(failure, "SELF_CHECK_HANDLED");
                evidence.Add("SelfCheck", "FAIL", "HARNESS_DEFECT", "Normal assertion fails without crash dump", failure.Message);
                return evidence.Finish();
            case "managed":
                new Thread(() => throw new InvalidOperationException("Synthetic harness managed crash")).Start();
                Thread.Sleep(Timeout.Infinite);
                break;
            case "failfast": Environment.FailFast("Synthetic harness FailFast"); break;
            case "native": NativeFault(); break;
        }
        throw new InvalidOperationException("Crash self-check unexpectedly returned");
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Fault();
    private static void NativeFault()
    {
        byte[] instructions = [0x48, 0x31, 0xc0, 0x48, 0x89, 0x00, 0xc3];
        nint memory = VirtualAlloc(0, (nuint)instructions.Length, 0x3000, 0x40);
        if (memory == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try { Marshal.Copy(instructions, 0, memory, instructions.Length); Marshal.GetDelegateForFunctionPointer<Fault>(memory)(); }
        finally { VirtualFree(memory, 0, 0x8000); }
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint VirtualAlloc(nint address, nuint size, uint allocation, uint protection);
    [DllImport("kernel32.dll")] private static extern bool VirtualFree(nint address, nuint size, uint freeType);
}
