using System;
using System.IO;
using System.Text;

namespace VPet.Plugin.VPetLink;

internal static class HookFile
{
    private static readonly UTF8Encoding Encoding = new(false, true);

    internal static string? Read(string file)
    {
        if (new FileInfo(file).LinkTarget != null)
            throw new IOException(Loc.Text("hooks.json 是链接文件，请手动配置联动。"));
        try { return File.ReadAllText(file, Encoding); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static bool Update(string file, bool remove, Func<string?, string?> edit)
    {
        var directory = Path.GetDirectoryName(file)!;
        var existing = Read(file);
        if (existing == null && remove) return false;

        var updated = edit(existing);
        if (updated == null || updated == existing) return false;
        if (!remove) Directory.CreateDirectory(directory);

        // 在同一目录写好新文件，保留上一个版本，并检测编辑期间的并发改动。
        string staging = Path.Combine(directory, Path.GetRandomFileName());
        try
        {
            File.WriteAllText(staging, updated + Environment.NewLine, Encoding);
            if (existing == null)
                File.Move(staging, file);
            else
            {
                if (Read(file) != existing)
                    throw new IOException(Loc.Text("配置已被其他程序更新，请重试。"));
                File.Replace(staging, file, file + $".vpetlink-{DateTime.Now:yyyyMMdd-HHmmss-fff}.bak");
            }
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
        }
        return true;
    }
}
