using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Principal;
using Microsoft.VisualBasic.FileIO;

namespace VPet.Plugin.VPetLink;

internal static class PetData
{
    // 进程启动时决定存档范围。插件运行期间所有桌宠和异步回调使用同一选择。
    internal static bool Isolated { get; } =
        Environment.GetCommandLineArgs().Skip(1).Contains("--vpetlink-dev", StringComparer.OrdinalIgnoreCase) ||
        Environment.GetEnvironmentVariable("VPETLINK_DEV") == "1";

    internal static string LegacyRoot => Path.Combine(AppContext.BaseDirectory, "ModData", "VPetLink");
    internal static string Root => Isolated
        ? Path.Combine(HookCache.UserRoot, "dev", "pets")
        : Path.Combine(HookCache.UserRoot, "pets");

    internal static void RequireSharedWrite()
    {
        if (Isolated) throw new IOException(Loc.Text("开发隔离模式下只能查看共用联动组件。"));
    }

    internal static bool Owned(FileSystemInfo item)
    {
        if (!item.Exists || item.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        using var identity = WindowsIdentity.GetCurrent();
        var owner = item is DirectoryInfo dir ? dir.GetAccessControl().GetOwner(typeof(SecurityIdentifier))
            : ((FileInfo)item).GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        return owner != null && owner.Equals(identity.User);
    }

    internal static void EnsureRoot()
    {
        var root = new DirectoryInfo(Root);
        if (Isolated) Ensure(root.Parent!.Parent!);
        Ensure(root.Parent!);
        Ensure(root);

        static void Ensure(DirectoryInfo part)
        {
            if (part.LinkTarget != null) throw new IOException(Loc.Text("请使用独立的本机桌宠数据目录。"));
            part.Create();
        }
    }

    internal static string Workspace(string slot) => Path.Combine(Root, $"work{Uri.EscapeDataString(slot)}.pet");
    internal static string LegacyWorkspace(string slot) => Path.Combine(LegacyRoot, Path.GetFileName(Workspace(slot)));

    internal static bool LegacyAvailable =>
        !Isolated && Directory.Exists(LegacyRoot) &&
        new DirectoryInfo(LegacyRoot) is { LinkTarget: null, Parent.LinkTarget: null };

    // 旧 ModData 可能由多位 Windows 用户共用。只迁移当前用户的问答与笔记，客户端登录不跨目录复制。
    internal static void PrepareWorkspace(string slot)
    {
        EnsureRoot();
        var target = new DirectoryInfo(Workspace(slot));
        if (target.LinkTarget != null) throw new IOException(Loc.Text("桌宠工作区不能是链接。"));
        if (target.Exists) return;
        var old = new DirectoryInfo(LegacyWorkspace(slot));
        if (!LegacyAvailable || !Owned(old)) { target.Create(); return; }

        var stage = Directory.CreateDirectory(Path.Combine(Root, "import-" + Guid.NewGuid().ToString("N")));
        try
        {
            void Copy(FileInfo source)
            {
                if (!Owned(source)) return;
                var path = Path.Combine(stage.FullName, Path.GetRelativePath(old.FullName, source.FullName));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                source.CopyTo(path);
            }
            foreach (var file in new[] { "Memory.md", "notes.json", "conversations/index.json" })
            {
                var source = new FileInfo(Path.Combine(old.FullName, file));
                if (source.Directory?.LinkTarget == null) Copy(source);
            }
            foreach (var folder in new[] { "conversations", "deepseek" })
            {
                var dir = new DirectoryInfo(Path.Combine(old.FullName, folder));
                if (!Owned(dir)) continue;
                foreach (var file in dir.EnumerateFiles("*.jsonl"))
                    if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out _)) Copy(file);
            }
            var providers = new DirectoryInfo(Path.Combine(old.FullName, "providers"));
            if (Owned(providers))
                foreach (var dir in providers.EnumerateDirectories())
                    if (Enum.GetNames<AgentKind>().Contains(dir.Name) && Owned(dir))
                        Copy(new FileInfo(Path.Combine(dir.FullName, "Memory.md")));
            Directory.Move(stage.FullName, target.FullName);
        }
        finally
        {
            if (Directory.Exists(stage.FullName)) Directory.Delete(stage.FullName, true);
        }
    }

    private static void VerifyOwnership(FileSystemInfo item)
    {
        if (!Owned(item)) throw new IOException(Loc.Text("工作区含链接或其他用户的数据，未清理。"));
        if (item is DirectoryInfo folder)
            foreach (var child in folder.EnumerateFileSystemInfos()) VerifyOwnership(child);
    }

    internal static void RecycleLegacy(string slot)
    {
        var old = new DirectoryInfo(LegacyWorkspace(slot));
        if (!LegacyAvailable) throw new IOException(Loc.Text("无法确认旧工作区归属。"));
        VerifyOwnership(old);
        PrepareWorkspace(slot);
        FileSystem.DeleteDirectory(old.FullName, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
    }

    internal static void RecycleChat(string slot)
    {
        var root = new DirectoryInfo(Workspace(slot));
        EnsureRoot();
        if (!root.Exists)
        {
            if (!LegacyAvailable || !Owned(new DirectoryInfo(LegacyWorkspace(slot)))) return;
            // 保留新版工作区，避免下次聊天时再次导入已清理的记录。
            PrepareWorkspace(slot);
            root.Refresh();
        }
        if (!Owned(root)) throw new IOException(Loc.Text("无法确认工作区归属。"));
        var items = new List<FileSystemInfo>();
        foreach (var name in new[] { "conversations", "deepseek", "providers" })
            items.Add(new DirectoryInfo(Path.Combine(root.FullName, name)));
        foreach (var name in new[] { "Memory.md", "notes.json" })
            items.Add(new FileInfo(Path.Combine(root.FullName, name)));
        foreach (var item in items.Where(i => i.Exists || i.LinkTarget != null)) VerifyOwnership(item);
        foreach (var item in items.Where(i => i.Exists))
        {
            if (item is DirectoryInfo)
                FileSystem.DeleteDirectory(item.FullName, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            else
                FileSystem.DeleteFile(item.FullName, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
        }
    }
}
