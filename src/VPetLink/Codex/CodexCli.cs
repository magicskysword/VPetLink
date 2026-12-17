using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VPet.Plugin.VPetLink;

internal static class CodexCli
{
    internal static string? FindNpm(string directory)
    {
        var modules = Path.Combine(directory, "node_modules", "@openai");
        var package = Path.Combine(modules, "codex");
        if (!File.Exists(Path.Combine(package, "bin", "codex.js"))) return null;

        // npm 的平台依赖可能在包内，也可能提升到同级。较早的 CLI 直接附带 vendor。
        string[] architectures = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? ["arm64", "x64"] : ["x64"];
        foreach (var architecture in architectures)
        {
            var platform = "codex-win32-" + architecture;
            var target = architecture == "arm64" ? "aarch64-pc-windows-msvc" : "x86_64-pc-windows-msvc";
            string[] roots = [Path.Combine(package, "node_modules", "@openai", platform), Path.Combine(modules, platform), package];
            foreach (var root in roots)
            {
                var vendor = Path.Combine(root, "vendor", target);
                var exe = Path.Combine(vendor, "bin", "codex.exe");
                if (File.Exists(exe)) return exe;
                exe = Path.Combine(vendor, "codex", "codex.exe");
                if (File.Exists(exe)) return exe;
            }
        }
        return null;
    }

    private const string Family = "OpenAI.Codex_2p2nqsd0c76g0";
    private const int InsufficientBuffer = 122;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagesByPackageFamily(string family, ref uint count,
        [Out] IntPtr[]? names, ref uint length, IntPtr buffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagePathByFullName(string name, ref uint length, StringBuilder? path);

    internal static string? FindStore()
    {
        // 商店升级会更换带版本号的安装目录。只查询当前用户已注册的 Codex 包。
        uint count = 0, length = 0;
        if (GetPackagesByPackageFamily(Family, ref count, null, ref length, IntPtr.Zero) != InsufficientBuffer)
            return null;
        var names = new IntPtr[count];
        var buffer = Marshal.AllocHGlobal(checked((int)length * sizeof(char)));
        try
        {
            if (GetPackagesByPackageFamily(Family, ref count, names, ref length, buffer) != 0) return null;
            foreach (var name in names)
            {
                var fullName = Marshal.PtrToStringUni(name);
                uint size = 0;
                if (fullName == null || GetPackagePathByFullName(fullName, ref size, null) != InsufficientBuffer)
                    continue;
                var path = new StringBuilder(checked((int)size));
                if (GetPackagePathByFullName(fullName, ref size, path) != 0) continue;
                var exe = Path.Combine(path.ToString(), "app", "resources", "codex.exe");
                if (File.Exists(exe)) return exe;
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return null;
    }
}
