using System;
using System.Diagnostics;
using System.Threading;

string exe = @"E:\lambda\selfcode\CodeExplorer\bin\Debug\net10.0\codeexplorer.dll";
string proj = "E:/lambda/database";

void Bench(string label, string args)
{
    var psi = new ProcessStartInfo("dotnet", string.Format("\"{0}\" {1}", exe, args))
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
    };
    var sw = Stopwatch.StartNew();
    using var p = Process.Start(psi)!;
    long peakMem = 0;
    while (!p.HasExited)
    {
        try { p.Refresh(); if (p.WorkingSet64 > peakMem) peakMem = p.WorkingSet64; } catch { }
        Thread.Sleep(10);
    }
    p.WaitForExit();
    sw.Stop();
    double mb = peakMem / (1024.0 * 1024.0);
    Console.WriteLine(string.Format("  {0,-25} {1,5}ms  PeakMem: {2,6:F1} MB  Exit: {3}", label, sw.ElapsedMilliseconds, mb, p.ExitCode));
}

Console.WriteLine("=== Optimized Build - Memory & Performance ===");
Console.WriteLine();
Bench("index (82 files)", string.Format("index --force --quiet --path \"{0}\"", proj));
Bench("status", string.Format("status --path \"{0}\"", proj));
Bench("node --file", string.Format("node --file \"lua/connMgr/Rpc.lua\" --path \"{0}\"", proj));
Bench("sync (no-op)", string.Format("sync --path \"{0}\"", proj));
