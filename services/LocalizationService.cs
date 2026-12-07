using System;
using System.Globalization;
using System.Linq;
using System.Windows;

namespace GameBox.Services
{
    /// <summary>
    /// Manages external XAML localization dictionaries (<c>assets/localization/Strings.*.xaml</c>)
    /// and supports live language switching without restarting GameBox.
    /// </summary>
    public static class LocalizationService
    {
        public const string LangAuto = "Auto";
        public const string LangEnglish = "en";
        public const string LangItalian = "it";

        private const string StringsDictionaryPrefix = "/assets/localization/Strings.";

        /// <summary>User preference: "Auto", "en", or "it".</summary>
        public static string CurrentPreference { get; private set; } = LangAuto;

        /// <summary>Resolved active language code ("en" or "it").</summary>
        public static string CurrentLanguageCode { get; private set; } = LangEnglish;

        /// <summary>Raised after the active localization dictionary changes (passes resolved "en" or "it").</summary>
        public static event Action<string>? LanguageChanged;

        /// <summary>
        /// Loads and activates <c>/assets/localization/Strings.{code}.xaml</c> in <see cref="Application.Current"/>.
        /// </summary>
        public static void ApplyLanguage(string? preference = LangAuto)
        {
            CurrentPreference = NormalizePreference(preference);
            string resolved = ResolveLanguageCode(CurrentPreference);
            CurrentLanguageCode = resolved;

            var app = Application.Current;
            if (app == null) return;

            var merged = app.Resources.MergedDictionaries;
            var existing = merged.FirstOrDefault(d =>
                d.Source != null &&
                d.Source.OriginalString.Contains(StringsDictionaryPrefix, StringComparison.OrdinalIgnoreCase));

            var nextDict = new ResourceDictionary
            {
                Source = new Uri($"/assets/localization/Strings.{resolved}.xaml", UriKind.Relative)
            };

            if (existing != null)
            {
                int idx = merged.IndexOf(existing);
                merged[idx] = nextDict;
            }
            else
            {
                merged.Add(nextDict);
            }

            LanguageChanged?.Invoke(resolved);
        }

        /// <summary>
        /// Normalizes any persisted language preference string to "Auto", "en", or "it".
        /// </summary>
        public static string NormalizePreference(string? preference)
        {
            if (string.Equals(preference, LangItalian, StringComparison.OrdinalIgnoreCase))
                return LangItalian;
            if (string.Equals(preference, LangEnglish, StringComparison.OrdinalIgnoreCase))
                return LangEnglish;
            return LangAuto;
        }

        /// <summary>
        /// Resolves a preference ("Auto", "en", or "it") to a concrete dictionary code ("en" or "it").
        /// </summary>
        public static string ResolveLanguageCode(string preference)
        {
            if (string.Equals(preference, LangItalian, StringComparison.OrdinalIgnoreCase))
                return LangItalian;
            if (string.Equals(preference, LangEnglish, StringComparison.OrdinalIgnoreCase))
                return LangEnglish;

            string uiLang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            return string.Equals(uiLang, LangItalian, StringComparison.OrdinalIgnoreCase)
                ? LangItalian
                : LangEnglish;
        }

        /// <summary>
        /// Looks up a localized string from <see cref="Application.Current"/> resources, returning <paramref name="fallback"/> if missing.
        /// </summary>
        public static string Get(string key, string fallback = "")
        {
            if (Application.Current?.TryFindResource(key) is string value)
                return value;

            return string.IsNullOrEmpty(fallback) ? key : fallback;
        }

        /// <summary>
        /// Looks up a localized format string and formats it with <paramref name="args"/>.
        /// </summary>
        public static string Format(string key, string fallbackFormat, params object[] args)
        {
            string fmt = Get(key, fallbackFormat);
            try
            {
                return string.Format(CultureInfo.CurrentCulture, fmt, args);
            }
            catch
            {
                return string.Format(CultureInfo.InvariantCulture, fallbackFormat, args);
            }
        }
    }
}
