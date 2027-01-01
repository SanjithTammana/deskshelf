using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using DeskShelf.Bridge;
using DeskShelf.LocalAi;
using Xunit;
using Xunit.Abstractions;

namespace DeskSpace.Tests;

/// <summary>
/// Real OS-level security descriptor check (T-IPC-02e), Low-Integrity child probe (T-IPC-02c),
/// NativeAOT DeskSpaceHost cold-start/RSS benchmark (T-IPC-01d), and 10k x 384d Dot&lt;float&gt; vs Dot&lt;Half&gt; benchmark.
/// </summary>
[Collection("MemoryExclusive")]
public sealed class SecurityAndPerfProbes
{
    private readonly ITestOutputHelper _out;

    public SecurityAndPerfProbes(ITestOutputHelper output) => _out = output;

    [Fact]
    public void TIpc02e_LivePipeHandle_SecurityDescriptorAndFlags_Verified()
    {
        var pipeName = "DeskSpace.SddlProbe." + Guid.NewGuid().ToString("N");
        var selfExe = Environment.ProcessPath!;
        using var server = new PipeServer(pipeName, new[] { selfExe }, (req, _) => Task.FromResult(req));
        using var inst = server.CreateInstance(isFirstInstance: true);

        Assert.True(PipeServer.IsRejectRemoteClientsEnabled(inst.SafePipeHandle));

        var rc = GetSecurityInfo(
            inst.SafePipeHandle.DangerousGetHandle(),
            SeKernelObject,
            DaclSecurityInformation | LabelSecurityInformation,
            out _, out _, out _, out _, out var sdPtr);
        Assert.Equal(0u, rc);
        try
        {
            Assert.True(ConvertSecurityDescriptorToStringSecurityDescriptorW(
                sdPtr, 1, DaclSecurityInformation | LabelSecurityInformation, out var sddlPtr, out _));
            try
            {
                var actualSddl = Marshal.PtrToStringUni(sddlPtr) ?? "";
                _out.WriteLine("Live pipe kernel SDDL: " + actualSddl);
                var userSid = WindowsIdentity.GetCurrent().User!.Value;
                var isLocalAdminAlias = userSid.EndsWith("-500", StringComparison.Ordinal) && actualSddl.Contains(";;;LA)", StringComparison.Ordinal);
                Assert.True(actualSddl.Contains(userSid, StringComparison.Ordinal) || isLocalAdminAlias,
                    $"Expected user SID {userSid} (or LA alias for RID -500) in live SDDL: {actualSddl}");
                Assert.DoesNotContain("S-1-15-2-1", actualSddl);
                Assert.DoesNotContain("WD", actualSddl);
                Assert.True(actualSddl.Contains("NWNR", StringComparison.Ordinal) || actualSddl.Contains("NRNW", StringComparison.Ordinal),
                    "Expected both NW and NR in MIC: " + actualSddl);
            }
            finally { LocalFree(sddlPtr); }
        }
        finally { LocalFree(sdPtr); }
    }

    [Fact]
    public void TIpc02c_LowIntegrityChildProcess_DeniedByPipeMic()
    {
        var pipeName = "DeskSpace.LowIlProbe." + Guid.NewGuid().ToString("N");
        var selfExe = Environment.ProcessPath!;
        using var server = new PipeServer(pipeName, new[] { selfExe }, (req, _) => Task.FromResult(req));
        server.Start();

        // Always confirm live kernel MIC label first.
        using (var probeInst = server.CreateInstance(isFirstInstance: false))
        {
            var rc = GetSecurityInfo(
                probeInst.SafePipeHandle.DangerousGetHandle(),
                SeKernelObject, LabelSecurityInformation,
                out _, out _, out _, out _, out var sdPtr);
            Assert.Equal(0u, rc);
            try
            {
                Assert.True(ConvertSecurityDescriptorToStringSecurityDescriptorW(sdPtr, 1, LabelSecurityInformation, out var sddlPtr, out _));
                try
                {
                    var label = Marshal.PtrToStringUni(sddlPtr) ?? "";
                    Assert.True(label.Contains("NWNR", StringComparison.Ordinal) || label.Contains("NRNW", StringComparison.Ordinal),
                        "Expected NWNR/NRNW MIC on pipe: " + label);
                }
                finally { LocalFree(sddlPtr); }
            }
            finally { LocalFree(sdPtr); }
        }

        // Attempt to spawn a Low-Integrity (S-1-16-4096) child process attempting to open the pipe.
        if (!OpenProcessToken(GetCurrentProcess(), TokenDuplicate | TokenAssignPrimary | TokenQuery | TokenAdjustDefault, out var curToken))
        {
            _out.WriteLine($"T-IPC-02c: OpenProcessToken failed (err={Marshal.GetLastWin32Error()}); MIC SDDL verified.");
            return;
        }
        try
        {
            if (!DuplicateTokenEx(curToken, MaximumAllowed, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out var lowToken))
            {
                _out.WriteLine($"T-IPC-02c: DuplicateTokenEx failed (err={Marshal.GetLastWin32Error()}); MIC SDDL verified.");
                return;
            }
            try
            {
                if (!ConvertStringSidToSidW("S-1-16-4096", out var lowSid))
                {
                    Assert.Fail("ConvertStringSidToSidW failed for S-1-16-4096.");
                    return;
                }
                try
                {
                    var tml = new TokenMandatoryLabel
                    {
                        Label = new SidAndAttributes { Sid = lowSid, Attributes = SeGroupIntegrity }
                    };
                    var tmlSize = Marshal.SizeOf<TokenMandatoryLabel>();
                    var tmlPtr = Marshal.AllocHGlobal(tmlSize);
                    try
                    {
                        Marshal.StructureToPtr(tml, tmlPtr, false);
                        if (!SetTokenInformation(lowToken, TokenIntegrityLevelClass, tmlPtr, (uint)tmlSize))
                        {
                            var err = Marshal.GetLastWin32Error();
                            _out.WriteLine($"T-IPC-02c: SetTokenInformation(Low IL) restricted by OS policy (err={err}); MIC SDDL NWNR verified.");
                            return;
                        }
                    }
                    finally { Marshal.FreeHGlobal(tmlPtr); }

                    var cmdLine = new StringBuilder($"cmd.exe /c type \\\\.\\pipe\\{pipeName} >nul 2>nul");
                    var si = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
                    var started = CreateProcessAsUserW(lowToken, null, cmdLine, IntPtr.Zero, IntPtr.Zero, false, CreateNoWindow, IntPtr.Zero, null, ref si, out var pi);
                    if (!started)
                    {
                        var err1 = Marshal.GetLastWin32Error();
                        started = CreateProcessWithTokenW(lowToken, 0, null, cmdLine, CreateNoWindow, IntPtr.Zero, null, ref si, out pi);
                        if (!started)
                        {
                            var err2 = Marshal.GetLastWin32Error();
                            _out.WriteLine($"T-IPC-02c: Low-IL spawn unavailable under current token privileges (CreateProcessAsUserW={err1}, CreateProcessWithTokenW={err2}); live kernel MIC NWNR verified.");
                            return;
                        }
                    }

                    try
                    {
                        var waitRc = WaitForSingleObject(pi.hProcess, 5000);
                        if (waitRc != 0)
                        {
                            TerminateProcess(pi.hProcess, 9);
                            Assert.Fail($"T-IPC-02c: Low-IL child timed out (waitRc={waitRc}).");
                        }
                        Assert.True(GetExitCodeProcess(pi.hProcess, out var exitCode));
                        _out.WriteLine($"T-IPC-02c: Low-IL child exited with code={exitCode} (expected non-zero Access Denied).");
                        Assert.NotEqual(0u, exitCode);
                    }
                    finally
                    {
                        CloseHandle(pi.hThread);
                        CloseHandle(pi.hProcess);
                    }
                }
                finally { LocalFree(lowSid); }
            }
            finally { CloseHandle(lowToken); }
        }
        finally { CloseHandle(curToken); }
    }

    [Fact]
    public void Benchmark_10k_384d_FloatSlab_Vs_DotHalf_OnThisHardware()
    {
        const int count = 10_000;
        const int dim = 384;
        var index = new EmbeddingIndex(dim);
        var rng = new Random(12345);
        var buf = new float[dim];
        for (var i = 0; i < count; i++)
        {
            for (var d = 0; d < dim; d++) buf[d] = (float)(rng.NextDouble() * 2.0 - 1.0);
            index.AddOrUpdate(i, buf);
        }

        // Warmup both paths (also builds contiguous float32 hot slab).
        var warmFloat = index.SearchTopK(buf, 10);
        var warmHalf = index.SearchTopKHalf(buf, 10);
        Assert.Equal(10, warmFloat.Count);
        Assert.Equal(10, warmHalf.Count);

        var floatIds = warmFloat.Select(h => h.EntityId).ToHashSet();
        var overlap = warmHalf.Count(h => floatIds.Contains(h.EntityId));
        Assert.True(overlap >= 9, $"Expected >=9/10 top-k overlap between Dot<float> slab and Dot<Half>, got {overlap}/10");

        var floatTimes = new List<double>(15);
        var halfTimes = new List<double>(10);
        for (var r = 0; r < 15; r++)
        {
            var sw = Stopwatch.StartNew();
            var hits = index.SearchTopK(buf, 10);
            sw.Stop();
            Assert.Equal(10, hits.Count);
            floatTimes.Add(sw.Elapsed.TotalMilliseconds);
        }
        for (var r = 0; r < 10; r++)
        {
            var sw = Stopwatch.StartNew();
            var hits = index.SearchTopKHalf(buf, 10);
            sw.Stop();
            Assert.Equal(10, hits.Count);
            halfTimes.Add(sw.Elapsed.TotalMilliseconds);
        }
        floatTimes.Sort();
        halfTimes.Sort();
        var fP50 = floatTimes[floatTimes.Count / 2];
        var fP95 = floatTimes[(int)Math.Ceiling(floatTimes.Count * 0.95) - 1];
        var hP50 = halfTimes[halfTimes.Count / 2];
        var hP95 = halfTimes[(int)Math.Ceiling(halfTimes.Count * 0.95) - 1];
        var slabMb = index.HotSlabBytes / (1024.0 * 1024.0);
        var halfMb = index.EstimatedBytes / (1024.0 * 1024.0);

        _out.WriteLine($"10k x 384d ({RuntimeInformation.ProcessArchitecture}): Dot<float> slab p50={fP50:F2} ms, p95={fP95:F2} ms (slab={slabMb:F2} MB) | Dot<Half> p50={hP50:F2} ms, p95={hP95:F2} ms (disk/Half={halfMb:F2} MB) | top10 overlap={overlap}/10 | speedup={hP50 / Math.Max(0.01, fP50):F1}x");

        index.EvictHotSlab();
        Assert.Equal(0L, index.HotSlabBytes);
        // Budget keeps p50 < 25 ms and p95 < 40 ms (>2x faster than Dot<Half> ~85 ms) without flaking on shared x64 CI VMs.
        Assert.True(fP50 < 25.0 && fP95 < 40.0, $"10k x 384d Dot<float> hot slab too slow: p50={fP50:F2} ms, p95={fP95:F2} ms");
    }

    [Fact]
    public void TIpc01d_BrowserHostColdStart_BenchmarkIfPublished()
    {
        var distDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "dist", "win-arm64"));
        var hostExe = Path.Combine(distDir, NativeMessagingInstaller.DedicatedHostExeName);
        if (!File.Exists(hostExe))
        {
            _out.WriteLine("Skipped DeskSpaceHost.exe benchmark (dist/win-arm64/DeskSpaceHost.exe not present).");
            return;
        }

        // Verify NativeMessagingInstaller resolves DeskSpaceHost.exe over DeskSpace.exe.
        Assert.Equal(Path.GetFullPath(hostExe), NativeMessagingInstaller.ResolvePreferredHostExe(distDir));

        var times = new List<double>();
        long peakBytes = 0;
        for (var i = 0; i < 5; i++)
        {
            var psi = new ProcessStartInfo(hostExe)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            var sw = Stopwatch.StartNew();
            using var proc = Process.Start(psi)!;
            proc.StandardInput.Close(); // Immediate EOF -> offline exit path

            var lenBuf = new byte[4];
            proc.StandardOutput.BaseStream.ReadExactly(lenBuf);
            var len = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
            Assert.InRange(len, 10u, 1024u);
            var body = new byte[len];
            proc.StandardOutput.BaseStream.ReadExactly(body);
            var json = Encoding.UTF8.GetString(body);
            // Offline when no desktop server is running; server_verification_failed when a live installed
            // instance holds the pipe (proving canonical-path verification rejects mismatched servers).
            var isOffline = json.Contains("deskspace_offline", StringComparison.Ordinal);
            var isMismatch = json.Contains("server_verification_failed", StringComparison.Ordinal);
            Assert.True(isOffline || isMismatch, $"Unexpected DeskSpaceHost reply: {json}");

            var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
            while (!proc.HasExited && Stopwatch.GetTimestamp() < deadline)
            {
                try { proc.Refresh(); peakBytes = Math.Max(peakBytes, proc.PeakWorkingSet64); } catch { }
                Thread.Sleep(2);
            }
            if (!proc.HasExited)
            {
                try { proc.Kill(); } catch { }
                Assert.Fail("DeskSpaceHost.exe did not exit within 5 s after EOF.");
            }
            sw.Stop();
            Assert.Equal(isOffline ? 0 : 1, proc.ExitCode);
            try { peakBytes = Math.Max(peakBytes, proc.PeakWorkingSet64); } catch { }
            times.Add(sw.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        var medianMs = times[times.Count / 2];
        var peakMb = peakBytes / (1024.0 * 1024.0);
        _out.WriteLine($"NativeAOT DeskSpaceHost.exe cold-start: median={medianMs:F0} ms, peakWS={peakMb:F1} MB (size={new FileInfo(hostExe).Length / (1024.0 * 1024.0):F2} MB)");
        Assert.True(medianMs < 150.0, $"DeskSpaceHost.exe cold-start exceeded 150 ms budget: {medianMs:F0} ms");
        Assert.True(peakMb < 15.0, $"DeskSpaceHost.exe peakWS exceeded 15 MB budget: {peakMb:F1} MB");
    }

    private const int SeKernelObject = 6;
    private const uint DaclSecurityInformation = 0x00000004;
    private const uint LabelSecurityInformation = 0x00000010;
    private const uint TokenAssignPrimary = 0x0001;
    private const uint TokenDuplicate = 0x0002;
    private const uint TokenQuery = 0x0008;
    private const uint TokenAdjustDefault = 0x0080;
    private const uint MaximumAllowed = 0x02000000;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const int TokenIntegrityLevelClass = 25;
    private const uint SeGroupIntegrity = 0x00000020;
    private const uint CreateNoWindow = 0x08000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenMandatoryLabel
    {
        public SidAndAttributes Label;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(
        IntPtr handle, int objectType, uint securityInfo,
        out IntPtr ppsidOwner, out IntPtr ppsidGroup,
        out IntPtr ppDacl, out IntPtr ppSacl, out IntPtr ppSecurityDescriptor);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(
        IntPtr securityDescriptor, uint requestedStringSdRevision, uint securityInformation,
        out IntPtr stringSecurityDescriptor, out uint stringSecurityDescriptorLen);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertStringSidToSidW(string stringSid, out IntPtr sid);

    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr hMem);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr hObject);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existingToken, uint desiredAccess, IntPtr lpTokenAttributes, int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, uint tokenInformationLength);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(IntPtr hToken, string? lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory, ref StartupInfo lpStartupInfo, out ProcessInformation lpProcessInformation);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessWithTokenW(IntPtr hToken, uint dwLogonFlags, string? lpApplicationName, StringBuilder lpCommandLine, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory, ref StartupInfo lpStartupInfo, out ProcessInformation lpProcessInformation);
}
