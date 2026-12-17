using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace VPet.Plugin.VPetLink;

internal sealed class PetWorkspace(string storage, string slot)
{
    // 每个存档只有一个固定格式的笔记文件。模型提供的名字是字典键。
    private readonly string _directory = Path.Combine(storage, $"work{Uri.EscapeDataString(slot)}.pet");

    internal static PetWorkspace For(string slot) => new(PetData.Root, slot);

    internal string DirectoryPath()
    {
        if (storage == PetData.Root) PetData.PrepareWorkspace(slot);
        var dir = Directory.CreateDirectory(_directory);
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException(Loc.Text("桌宠工作区需要独立的本地目录。"));
        return dir.FullName;
    }

    internal string Notes(string action, string name, string text, string? directory = null)
    {
        string path = Path.Combine(directory ?? DirectoryPath(), "notes.json");
        var file = new FileInfo(path);
        if (file.Exists && ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length > 2 * 1024 * 1024))
            throw new IOException(Loc.Text("工作区笔记文件异常。"));
        var notes = file.Exists
            ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))
                ?? throw new IOException(Loc.Text("无法读取工作区笔记。"))
            : new();
        if (action == "list_notes") return JsonSerializer.Serialize(notes.Keys);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 72 || name.Any(char.IsControl))
            throw new IOException(Loc.Text("笔记名需为 1 至 72 个字符。"));
        if (action == "read_note") return notes.GetValueOrDefault(name) ?? Loc.Text("没有这条笔记。");
        if (action != "write_note" || text.Length is 0 or > 4000 || (!notes.ContainsKey(name) && notes.Count >= 64))
            throw new IOException(Loc.Text("每只桌宠最多保存 64 条笔记，每条限 1 至 4000 字。"));

        notes[name] = text;
        var staging = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, notes);
            File.Move(staging, path, true);
        }
        finally { File.Delete(staging); }
        return Loc.Format($"已经记在「{name}」里啦。");
    }
}
