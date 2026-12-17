using System;
using System.Globalization;
#if WINDOWS
using System.Collections.Generic;
using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using LinePutScript.Localization.WPF;
#endif

namespace VPet.Plugin.VPetLink;

internal static class Loc
{
#if WINDOWS
    private sealed class Catalog
    {
        public Dictionary<string, string> Labels { get; init; } = new();
        public Dictionary<string, string> Messages { get; init; } = new();
    }

    private static readonly Lazy<Catalog> English = Load("en");
    private static readonly Lazy<Catalog> Japanese = Load("ja");
    private static readonly Lazy<Catalog> Traditional = Load("zh-Hant");

    private static Lazy<Catalog> Load(string language) => new(() =>
    {
        using var data = typeof(Loc).Assembly.GetManifestResourceStream($"VPetLink.Localization.{language}.json");
        return data == null ? new() : JsonSerializer.Deserialize<Catalog>(data) ?? new();
    });

    internal static string Language
    {
        get
        {
            var language = LocalizeCore.CurrentCulture;
            if (string.IsNullOrEmpty(language) || language == "null")
                language = CultureInfo.CurrentUICulture.Name;
            if (language.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return "en";
            if (language.StartsWith("ja", StringComparison.OrdinalIgnoreCase)) return "ja";
            if (language.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase) ||
                language.Equals("zh-TW", StringComparison.OrdinalIgnoreCase) ||
                language.Equals("zh-HK", StringComparison.OrdinalIgnoreCase) ||
                language.Equals("zh-MO", StringComparison.OrdinalIgnoreCase)) return "zh-Hant";
            return "zh-Hans";
        }
    }

    internal static string Text(string source) => Translate(source, Language);

    internal static string ListSeparator => Language == "en" ? ", " : "、";

    internal static void Attach(FrameworkElement view, Action refresh)
    {
        var labels = new Labels(view, refresh);
        view.Resources.MergedDictionaries.Add(labels);
    }

    // 资源仅在本窗口生效。通过宿主的弱事件更新标签，保留输入框、焦点和对话记录。
    private sealed class Labels : ResourceDictionary
    {
        private readonly FrameworkElement _view;
        private readonly Action _refresh;
        private string _language = Language;

        internal Labels(FrameworkElement view, Action refresh)
        {
            _view = view;
            _refresh = refresh;
            LoadLabels();
            PropertyChangedEventManager.AddHandler(LocalizeCore.BindingNotify, Changed, string.Empty);
        }

        private void LoadLabels()
        {
            _view.Language = XmlLanguage.GetLanguage(_language);
            this["VPetLink.Font"] = new FontFamily(_language switch
            {
                "ja" => "Yu Gothic UI, Meiryo UI",
                "zh-Hant" => "Microsoft JhengHei UI",
                "en" => "Segoe UI",
                _ => "Microsoft YaHei UI"
            });
            foreach (var key in English.Value.Labels.Keys)
                this["VPetLink." + key] = Translate(key, _language);
        }

        private void Changed(object? sender, PropertyChangedEventArgs e)
        {
            if (!_view.Dispatcher.CheckAccess())
            {
                _view.Dispatcher.InvokeAsync(() => Changed(sender, e));
                return;
            }
            if (_language == Language) return;
            _language = Language;
            LoadLabels();
            _refresh();
        }
    }

    internal static string Translate(string source, string language)
    {
        var table = language switch
        {
            "en" => English,
            "ja" => Japanese,
            "zh-Hant" => Traditional,
            _ => null
        };
        return table != null && (table.Value.Messages.TryGetValue(source, out var value) ||
            table.Value.Labels.TryGetValue(source, out value)) ? value : source;
    }
#else
    // 共享的钩子配置代码也编入独立转发器，那里没有游戏语言环境。
    internal static string Text(string source) => source;
#endif

    // 先翻译格式串，再代入原始参数，避免把玩家输入或会话标题当成翻译键。
    internal static string Format(FormattableString source) =>
        string.Format(CultureInfo.CurrentCulture, Text(source.Format), source.GetArguments());
}
