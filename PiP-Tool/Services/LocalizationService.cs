using System;
using System.Globalization;
using System.Linq;
using System.Windows;

namespace PiP_Tool.Services
{
    /// <summary>
    /// アプリ全体の表示言語（日本語／英語）を動的に切り替えるサービス
    /// </summary>
    public static class LocalizationService
    {
        private const string JaDictionaryUri = "Resources/Strings/StringResources.xaml";
        private const string EnDictionaryUri = "Resources/Strings/StringResources.en.xaml";

        /// <summary>
        /// 言語リソース辞書が切り替わった後に発火するイベント
        /// </summary>
        public static event EventHandler LanguageChanged;

        /// <summary>
        /// 現在適用されている実効言語コード（"ja" または "en"）
        /// </summary>
        public static string CurrentLanguage { get; private set; } = "ja";

        /// <summary>
        /// 設定値（"auto" / "ja" / "en"）から実効言語コード（"ja" / "en"）を決定する
        /// </summary>
        public static string ResolveEffectiveLanguage(string setting)
        {
            if (string.Equals(setting, "ja", StringComparison.OrdinalIgnoreCase))
                return "ja";
            if (string.Equals(setting, "en", StringComparison.OrdinalIgnoreCase))
                return "en";

            string iso = CultureInfo.CurrentUICulture?.TwoLetterISOLanguageName ?? "en";
            return string.Equals(iso, "ja", StringComparison.OrdinalIgnoreCase) ? "ja" : "en";
        }

        /// <summary>
        /// 指定した言語設定（省略時は AppSettings.Instance.UiLanguage）の辞書をアプリケーションへ適用する
        /// </summary>
        public static void ApplyLanguage(string setting = null)
        {
            string effective = ResolveEffectiveLanguage(setting ?? AppSettings.Instance.UiLanguage);
            var app = Application.Current;
            if (app?.Resources?.MergedDictionaries == null)
            {
                CurrentLanguage = effective;
                return;
            }

            var merged = app.Resources.MergedDictionaries;
            var existing = merged
                .Where(d => d?.Source != null &&
                            d.Source.OriginalString.IndexOf("StringResources", StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();

            string targetUri = effective == "en" ? EnDictionaryUri : JaDictionaryUri;
            var newDict = new ResourceDictionary
            {
                Source = new Uri(targetUri, UriKind.Relative)
            };

            merged.Add(newDict);
            foreach (var old in existing)
            {
                merged.Remove(old);
            }

            CurrentLanguage = effective;
            LanguageChanged?.Invoke(null, EventArgs.Empty);
        }

        /// <summary>
        /// 現在の言語辞書から文字列リソースを取得する（未登録時はキー名をそのまま返す）
        /// </summary>
        public static string Get(string key)
        {
            if (string.IsNullOrEmpty(key))
                return string.Empty;

            var value = Application.Current?.TryFindResource(key);
            return value as string ?? key;
        }

        /// <summary>
        /// 現在の言語辞書から書式付き文字列リソースを取得して整形する
        /// </summary>
        public static string Format(string key, params object[] args)
        {
            return string.Format(Get(key), args);
        }
    }
}
