using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using DeskShelf.Bridge;
using DeskShelf.LocalAi;
using Xunit;
using Xunit.Abstractions;

namespace DeskSpace.Tests;

/// <summary>
/// Real OS-level security descriptor check (T-IPC-02e/c), single-file --browser-host
/// cold-start/RSS benchmark (T-IPC-01d), and 10k x 384d ARM64 NEON Dot&lt;Half&gt; benchmark.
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

        // Read back the actual kernel DACL + MIC label from the live pipe handle (not just the input string!).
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
                Assert.Contains(userSid, actualSddl);
                Assert.DoesNotContain("S-1-15-2-1", actualSddl); // Zero AppContainer
                Assert.DoesNotContain("WD", actualSddl);         // Zero Everyone
                Assert.True(actualSddl.Contains("NWNR", StringComparison.Ordinal) || actualSddl.Contains("NRNW", StringComparison.Ordinal), "Expected both NW and NR in MIC: " + actualSddl);
            }
            finally { LocalFree(sddlPtr); }
        }
        finally { LocalFree(sdPtr); }
    }

    [Fact]
    public void Benchmark_10k_384d_DotHalf_OnThisHardware()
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

        // Warmup
        _ = index.SearchTopK(buf, 10);

        var times = new List<double>(10);
        for (var r = 0; r < 10; r++)
        {
            var sw = Stopwatch.StartNew();
            var hits = index.SearchTopK(buf, 10);
            sw.Stop();
            Assert.Equal(10, hits.Count);
            times.Add(sw.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        var p50 = times[times.Count / 2];
        var p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
        _out.WriteLine($"10k x 384d Half Dot scan ({RuntimeInformation.ProcessArchitecture}): p50={p50:F2} ms, p95={p95:F2} ms, est={index.EstimatedBytes / (1024.0 * 1024.0):F2} MB");
        Assert.True(p95 < 150.0, $"10k x 384d p95 unexpectedly slow: {p95:F2} ms");
    }

    [Fact]
    public void TIpc01d_BrowserHostColdStart_BenchmarkIfPublished()
    {
        var exe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "dist", "win-arm64", "DeskShelf.exe"));
        if (!File.Exists(exe))
        {
            _out.WriteLine("Skipped --browser-host benchmark (dist/win-arm64/DeskShelf.exe not present).");
            return;
        }

        var times = new List<double>();
        long peakBytes = 0;
        for (var i = 0; i < 3; i++)
        {
            var psi = new ProcessStartInfo(exe, "--browser-host")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            var sw = Stopwatch.StartNew();
            using var proc = Process.Start(psi)!;
            proc.StandardInput.Close(); // Immediate EOF -> offline exit path
            while (!proc.HasExited)
            {
                try { proc.Refresh(); peakBytes = Math.Max(peakBytes, proc.PeakWorkingSet64); } catch { }
                Thread.Sleep(5);
            }
            sw.Stop();
            times.Add(sw.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        var medianMs = times[times.Count / 2];
        var peakMb = peakBytes / (1024.0 * 1024.0);
        _out.WriteLine($"Single-file --browser-host cold-start: median={medianMs:F0} ms, peakWS={peakMb:F1} MB (NativeAOT split threshold: >150 ms or >15 MB)");
    }

    private const int SeKernelObject = 6;
    private const uint DaclSecurityInformation = 0x00000004;
    private const uint LabelSecurityInformation = 0x00000010;

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(
        IntPtr handle, int objectType, uint securityInfo,
        out IntPtr ppsidOwner, out IntPtr ppsidGroup,
        out IntPtr ppDacl, out IntPtr ppSacl, out IntPtr ppSecurityDescriptor);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(
        IntPtr securityDescriptor, uint requestedStringSdRevision, uint securityInformation,
        out IntPtr stringSecurityDescriptor, out uint stringSecurityDescriptorLen);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
