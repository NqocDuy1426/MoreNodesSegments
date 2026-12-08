using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Diagnostics;
using Mono.Cecil;
using Mono.Cecil.Cil;

class VerifyWaitForAllPaths
{
    private static int s_pass = 0;
    private static int s_fail = 0;

    static void Assert(bool cond, string msg)
    {
        if (cond) { Console.WriteLine("  [PASS] " + msg); s_pass++; }
        else { Console.WriteLine("  [FAIL] " + msg); s_fail++; }
    }

    // Mimics TM:PE CustomPathFind private field layout
    class MockCustomPathFind
    {
        public readonly object queueLock_ = new object();
        public uint queueFirst_ = 0;
        public uint calculating_ = 0;
        public bool terminated_ = false;
    }

    // Mimics vanilla PathFind private field layout
    class MockVanillaPathFind
    {
        public readonly object m_queueLock = new object();
        public uint m_queueFirst = 0;
        public uint m_calculating = 0;
        public int m_queuedPathCount = 0;
        public bool m_terminated = false;
    }

    static void CheckCompiledIl(string dllPath)
    {
        var asmDef = AssemblyDefinition.ReadAssembly(dllPath);
        var tlcType = asmDef.MainModule.GetType("MoreNetworkCapacityRenew.TransportLineCompatibility");
        Assert(tlcType != null, Path.GetFileName(dllPath) + " contains TransportLineCompatibility");

        var safeWait = tlcType.Methods.FirstOrDefault(m => m.Name == "SafeWaitForAllPaths" && m.HasBody);
        Assert(safeWait != null, Path.GetFileName(dllPath) + " contains SafeWaitForAllPaths");

        bool hasMaxStall30s = safeWait.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldc_I4 && Convert.ToInt64(i.Operand) == 30000);
        bool hasMaxTotal10m = safeWait.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldc_I4 && Convert.ToInt64(i.Operand) == 600000);
        bool checksCountField = safeWait.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "queuedPathCount_");
        Assert(hasMaxStall30s && hasMaxTotal10m, Path.GetFileName(dllPath) + " SafeWaitForAllPaths uses 30s zero-progress stall guard & 600s cap (no 1.5s premature bailout)");
        Assert(checksCountField, Path.GetFileName(dllPath) + " SafeWaitForAllPaths checks queuedPathCount_/m_queuedPathCount as progress signal");
    }

    static void RunRuntimeTests(string dllPath)
    {
        Assembly asm = Assembly.LoadFrom(dllPath);
        Type tlcType = asm.GetType("MoreNetworkCapacityRenew.TransportLineCompatibility");
        MethodInfo safeWait = tlcType.GetMethod("SafeWaitForAllPaths", BindingFlags.Public | BindingFlags.Static);
        Assert(safeWait != null, "Loaded SafeWaitForAllPaths via reflection from " + Path.GetFileName(dllPath));

        // 1. TM:PE CustomPathFind active drain exceeding old 1500ms cutoff (~2.2s drain)
        var cpf = new MockCustomPathFind { queueFirst_ = 100, calculating_ = 1 };
        bool workerDone = false;
        var worker = new Thread(() =>
        {
            for (int step = 0; step < 11; step++)
            {
                Thread.Sleep(200);
                lock (cpf.queueLock_)
                {
                    cpf.calculating_ = (uint)(step + 2);
                    cpf.queueFirst_ = (uint)(100 - (step + 1) * 9);
                }
            }
            lock (cpf.queueLock_)
            {
                cpf.queueFirst_ = 0;
                cpf.calculating_ = 0;
                workerDone = true;
                Monitor.PulseAll(cpf.queueLock_);
            }
        });
        worker.IsBackground = true;
        var sw = Stopwatch.StartNew();
        worker.Start();
        safeWait.Invoke(null, new object[] { cpf });
        sw.Stop();
        worker.Join(5000);

        Assert(workerDone && cpf.queueFirst_ == 0 && cpf.calculating_ == 0,
            "SafeWaitForAllPaths did NOT abort at 1.5s while TM:PE queue actively drained (~" + sw.ElapsedMilliseconds + "ms)");
        Assert(sw.ElapsedMilliseconds >= 2000 && sw.ElapsedMilliseconds < 5000,
            "SafeWaitForAllPaths woke promptly on PulseAll once drained (" + sw.ElapsedMilliseconds + "ms)");

        // 2. Vanilla PathFind active drain exceeding old 1500ms cutoff (~1.8s drain)
        var vpf = new MockVanillaPathFind { m_queueFirst = 50, m_calculating = 2, m_queuedPathCount = 50 };
        bool vanillaDone = false;
        var vWorker = new Thread(() =>
        {
            for (int step = 0; step < 9; step++)
            {
                Thread.Sleep(200);
                lock (vpf.m_queueLock)
                {
                    vpf.m_queuedPathCount = Math.Max(0, 50 - (step + 1) * 5);
                    vpf.m_queueFirst = (uint)Math.Max(1, 50 - (step + 1) * 5);
                    vpf.m_calculating = (uint)(10 + step);
                }
            }
            lock (vpf.m_queueLock)
            {
                vpf.m_queuedPathCount = 0;
                vpf.m_queueFirst = 0;
                vpf.m_calculating = 0;
                vanillaDone = true;
                Monitor.PulseAll(vpf.m_queueLock);
            }
        });
        vWorker.IsBackground = true;
        var sw2 = Stopwatch.StartNew();
        vWorker.Start();
        safeWait.Invoke(null, new object[] { vpf });
        sw2.Stop();
        vWorker.Join(5000);
        Assert(vanillaDone && vpf.m_queueFirst == 0 && vpf.m_calculating == 0 && vpf.m_queuedPathCount == 0 && sw2.ElapsedMilliseconds >= 1600,
            "SafeWaitForAllPaths drained vanilla PathFind queue cleanly past 1.5s (" + sw2.ElapsedMilliseconds + "ms)");

        // 3. Terminated worker exits immediately
        var deadCpf = new MockCustomPathFind { queueFirst_ = 999, calculating_ = 123, terminated_ = true };
        var sw3 = Stopwatch.StartNew();
        safeWait.Invoke(null, new object[] { deadCpf });
        sw3.Stop();
        Assert(sw3.ElapsedMilliseconds < 250,
            "SafeWaitForAllPaths returns immediately when terminated_==true (" + sw3.ElapsedMilliseconds + "ms)");
    }

    static int Main()
    {
        Console.WriteLine("==========================================================");
        Console.WriteLine("VERIFY WAITFORALLPATHS SAVE-TIME RACE FIX");
        Console.WriteLine("==========================================================");

        string betaDll = "/Users/nqocduy/CS_MoreNetworkCapacity_Renew/MoreNodesSegmentsBeta.dll";
        Assert(File.Exists(betaDll), "MoreNodesSegmentsBeta.dll exists");
        CheckCompiledIl(betaDll);
        RunRuntimeTests(betaDll);

        string localDll = "/Users/nqocduy/Library/Application Support/Colossal Order/Cities_Skylines/Addons/Mods/MoreNodesSegments/MoreNodesSegments.dll";
        if (File.Exists(localDll))
        {
            CheckCompiledIl(localDll);
        }

        Console.WriteLine("==========================================================");
        Console.WriteLine(string.Format("RESULTS: {0} PASSED, {1} FAILED", s_pass, s_fail));
        Console.WriteLine("==========================================================");
        return s_fail == 0 ? 0 : 1;
    }
}
