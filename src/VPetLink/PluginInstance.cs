using System;
using System.IO;
using System.Security.Principal;
using System.Threading;

namespace VPet.Plugin.VPetLink;

internal static class PluginInstance
{
    private static readonly System.Reflection.Assembly Assembly = typeof(VPetLinkPlugin).Assembly;

    internal static string Version => Assembly.GetName().Version?.ToString(3) ?? Loc.Text("未知版本");
    internal static string Location => Assembly.Location;

    // 本地作者的 info.lps 也可能带有上传目标 ID，以实际加载的程序集位置为准。
    internal static string Source(string location)
    {
        if (!Path.IsPathFullyQualified(location)) return Loc.Text("来源未知");
        var folder = new FileInfo(location).Directory;
        for (; folder != null; folder = folder.Parent)
        {
            if (folder.Parent?.Name is not ("1920960" or "2293870")) continue;
            var content = folder.Parent.Parent;
            if (content != null && content.Name.Equals("content", StringComparison.OrdinalIgnoreCase) &&
                content.Parent?.Name.Equals("workshop", StringComparison.OrdinalIgnoreCase) == true &&
                ulong.TryParse(folder.Name, out var id) && id > 0) return Loc.Text("创意工坊版");
        }
        return Loc.Text("本地版");
    }

    // 以命名对象的存续期占位，不持有线程锁。不同加载上下文、不同进程也能识别同一份存档。
    internal static Mutex? TryRegister(string slot)
    {
        using var user = WindowsIdentity.GetCurrent();
        string scope = PetData.Isolated ? "dev" : "pets";
        string key = Uri.EscapeDataString(slot).ToUpperInvariant();
        var lease = new Mutex(false, $@"Local\VPetLink.Instance.{user.User!.Value}.{scope}.{key}", out bool created);
        if (created) return lease;
        lease.Dispose();
        return null;
    }
}
