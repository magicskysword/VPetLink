using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using VPet_Simulator.Core;
using VPet_Simulator.Windows.Interface;

namespace VPet.Plugin.VPetLink;

internal sealed record PetVitals(bool Enabled, string? Name = null, string? Condition = null,
    double Food = 0, double Drink = 0, double Mood = 0, double MoodMax = 0, double Energy = 0,
    double EnergyMax = 0, double Health = 0, double Affection = 0, double AffectionMax = 0);

internal sealed record PetContext(DateTimeOffset Time, PetVitals Pet, string Activity, int Running, int Waiting)
{
    internal bool Due(PetContext? last, WorkOptions options)
    {
        if (last == null || last.Pet.Enabled != Pet.Enabled || Pet.Name != last.Pet.Name ||
            (Pet.Condition == "生病") != (last.Pet.Condition == "生病")) return true;
        var minutes = (Time - last.Time).TotalMinutes;
        if (minutes < 0 || minutes >= options.ContextMinutes) return true;
        if (minutes < options.CooldownMinutes || !Pet.Enabled) return false;

        var prior = last.Pet;
        bool Changed(double now, double before, double max, double priorMax) =>
            max > 0 && priorMax > 0 && Math.Abs(now / max - before / priorMax) * 100 > options.ChangePercent + 1e-8;
        return Changed(Pet.Food, prior.Food, Pet.EnergyMax, prior.EnergyMax)
            || Changed(Pet.Drink, prior.Drink, Pet.EnergyMax, prior.EnergyMax)
            || Changed(Pet.Health, prior.Health, 100, 100)
            || Changed(Pet.Mood, prior.Mood, Pet.MoodMax, prior.MoodMax)
            || Changed(Pet.Energy, prior.Energy, Pet.EnergyMax, prior.EnergyMax)
            || Changed(Pet.Affection, prior.Affection, Pet.AffectionMax, prior.AffectionMax);
    }
}

internal sealed record PersonaNames(string? Pet, string? Owner);

// 在桌宠的 Dispatcher 上读取本存档和当前角色实际加载的预设对话。
internal sealed class PetDialogue(Func<IGameSave?> gameSave, Func<bool> enabled,
    Func<IEnumerable<SelectText>> lines, Func<string> activity)
{
    private static readonly Regex NameToken = new(@"\{(?:桌宠名|主人名|name|hostname)\}");

    private IGameSave? Current() => enabled() ? gameSave() : null;

    private static string DisplayName(string? name, string fallback) =>
        string.IsNullOrWhiteSpace(name) ? fallback : name.Trim().ReplaceLineEndings(" ");

    internal string Name => DisplayName(gameSave()?.Name, Loc.Text("萝莉斯"));

    internal (string Text, PersonaNames? Names) RenderPersona(string template)
    {
        var save = gameSave();
        string? pet = null, owner = null;
        // 只记录模板用到的名字，替换结果中的花括号按名字原文保留。
        var text = NameToken.Replace(template, match => match.Value is "{桌宠名}" or "{name}"
            ? pet ??= DisplayName(save?.Name, Loc.Text("萝莉斯"))
            : owner ??= DisplayName(save?.HostName, Loc.Text("主人")));
        return (text, pet == null && owner == null ? null : new PersonaNames(pet, owner));
    }

    internal static readonly Dictionary<string, string> Topics = new()
    {
        ["greet"] = "你好", ["meal"] = "吃饭了吗？", ["drink"] = "你口渴吗？",
        ["play"] = "想玩吗", ["sleep"] = "困了吗", ["health"] = "身体还好吗？",
        ["mood"] = "你的心情是多少", ["level"] = "你的等级是多少"
    };

    internal PetContext Sample(PetSnapshot tasks)
    {
        var s = Current();
        static double Value(double n) => Math.Round(n, 1);
        var pet = s == null ? new PetVitals(false) :
            new PetVitals(true, s.Name, s.Mode switch
            {
                IGameSave.ModeType.Happy => "高兴", IGameSave.ModeType.Ill => "生病",
                IGameSave.ModeType.PoorCondition => "状态不佳", _ => "普通"
            },
            Value(s.StrengthFood), Value(s.StrengthDrink), Value(s.Feeling), Value(s.FeelingMax),
            Value(s.Strength), Value(s.StrengthMax), Value(s.Health), Value(s.Likability), Value(s.LikabilityMax));
        return new(DateTimeOffset.Now, pet, activity(), tasks.Running, tasks.Waiting);
    }

    internal object Snapshot(PetSnapshot tasks)
    {
        var s = Current();
        return new { context = Sample(tasks), level = s?.Level, experience = s?.Exp, money = s?.Money };
    }

    internal Action? Prepare(string topic)
    {
        var save = Current();
        if (save == null || !Topics.TryGetValue(topic, out var choice)) return null;
        var line = lines().FirstOrDefault(s => s.Choose == choice && s.CheckState(save) && Ordinary(s));
        if (line == null) return null;

        // 回复期间可能切换存档、关掉养成或跨过预设条件的阈值。
        return () =>
        {
            if (Current() != save || !line.CheckState(save) || !Ordinary(line)) return;
            if (line.Feeling != 0) save.FeelingChange(line.Feeling);
            if (line.Strength != 0) save.StrengthChange(line.Strength);
            if (line.StrengthFood != 0) save.StrengthChangeFood(line.StrengthFood);
            if (line.StrengthDrink != 0) save.StrengthChangeDrink(line.StrengthDrink);
            if (line.Health != 0) save.Health += line.Health;
            if (line.Exp != 0) save.Exp += line.Exp;
            if (line.Likability != 0) save.Likability += line.Likability;
        };
    }

    // 同名台词也可能来自其他模组。只接收日常问答的小幅变化。
    private static bool Ordinary(SelectText s) => s.Money == 0 && s.Feeling is >= -1 and <= 2 &&
        s.Strength is >= 0 and <= 1 && s.StrengthFood is >= 0 and <= 1 && s.StrengthDrink is >= 0 and <= 1 &&
        s.Health is >= 0 and <= 1 && s.Exp is >= 0 and <= 1 && s.Likability is >= -1 and <= 1;
}
