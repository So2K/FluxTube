using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal static class Program {
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool DeviceIoControl(SafeFileHandle file,uint code,IntPtr input,uint ins,IntPtr output,uint outs,out uint bytes,IntPtr overlap);
    static int Main() {
        var root=Path.Combine(Path.GetTempPath(),"FluxTubeDiskStats-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);var nested=Path.Combine(root,"nested");Directory.CreateDirectory(nested);
        var regular=Path.Combine(nested,"regular.bin");var sparse=Path.Combine(root,"sparse.bin");int errors=0;
        void Check(bool ok,string name){Console.WriteLine((ok?"PASS ":"FAIL ")+name);if(!ok)errors++;}
        try {
            File.WriteAllBytes(regular,new byte[12345]);File.SetAttributes(regular,FileAttributes.Hidden);
            using(var stream=new FileStream(sparse,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None)){
                Check(DeviceIoControl(stream.SafeFileHandle,0x000900C4,IntPtr.Zero,0,IntPtr.Zero,0,out _,IntPtr.Zero),"owned sparse fixture is supported");
                stream.SetLength(64L*1024*1024);stream.Position=0;stream.WriteByte(1);
            }
            var size=FluxTube.AppStats.MeasureDirectory(root);
            Check(size.Logical==64L*1024*1024+12345,"logical size includes the entire sparse file and nested hidden file");
            Check(size.Allocated>=12345 && size.Allocated<size.Logical/2,"allocated storage is reported separately from sparse logical length");
            Check(size.Skipped==0,"all accessible owned files are counted");
            Check(FluxTube.AppStats.MeasureDirectory(nested).Logical==12345,"subdirectory measurement includes hidden data");
            Check(FluxTube.AppStats.MeasureDirectory(root+"-missing")== (0L,0L,0),"missing directory has a consistent empty result");
            using(var changed=new FileStream(regular,FileMode.Open,FileAccess.Write,FileShare.Read))changed.SetLength(23456);
            Check(FluxTube.AppStats.MeasureDirectory(root).Logical==64L*1024*1024+23456,"a subsequent scan sees changed file sizes");
            FluxTube.Services.Paths.FixtureData=root;
            typeof(FluxTube.AppStats).GetMethod("RefreshDiskAsync",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!.Invoke(null,null);
            Check(FluxTube.App.Updated.WaitOne(5000) && FluxTube.AppStats.DiskReady && FluxTube.AppStats.DataLogicalBytes==64L*1024*1024+23456,"real background refresh publishes current logical and allocated totals");
            var summary=FluxTube.AppStats.DiskSummary();
            Check(summary.Split('\n').Length==3 && summary.Contains("File size (.fluxtube)") && summary.Contains("Allocated on disk") && summary.Contains("Media cache on disk"),"display labels distinguish all three measurements on separate lines");
            typeof(FluxTube.AppStats).GetField("_lastDiskTick",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!.SetValue(null,Environment.TickCount64-31000);
            typeof(FluxTube.AppStats).GetField("_lastGhTick",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!.SetValue(null,Environment.TickCount64);
            using(var changed=new FileStream(regular,FileMode.Open,FileAccess.Write,FileShare.Read))changed.SetLength(34567);
            FluxTube.AppStats.SampleLive();
            Check(FluxTube.App.Updated.WaitOne(5000) && FluxTube.AppStats.DataLogicalBytes==64L*1024*1024+34567,"viewed Settings refresh an already-ready result after 30 seconds without a UI-thread scan");
            FluxTube.Services.Paths.FixtureData=null;
        } finally {File.Delete(regular);File.Delete(sparse);Directory.Delete(nested);Directory.Delete(root);}
        return errors==0?0:1;
    }
}
namespace FluxTube {
    internal static class App {public static readonly AutoResetEvent Updated=new(false);public static void Post(Action action){action();Updated.Set();}public static void Invalidate(){} }
    internal static class L {public static string T(string ru,string en)=>en;}
    internal static class Shell {public static void Toast(string text,uint color,int duration){} }
    internal static class Th {public const uint Good=0;}
    internal static class Images {public static long GpuBytes=>0;public static int Count=>0;}
}
namespace FluxTube.Player { internal static class FixtureOnly{} }
namespace FluxTube.Services {
    internal static class Paths {public static string? FixtureData;public static string Data=>FixtureData??throw new InvalidOperationException("User data must not be read");public static string YtCache=>Path.Combine(Data,"ytcache");}
    internal static class DpiBypass {public static System.Net.IWebProxy? DynamicProxy=>null;}
    internal static class StreamProxy {public static double LastMbps=>0;public static long SessionBytes=>0;}
}
