using System;
using Windows.ApplicationModel.Resources;
using Windows.Globalization;
using Windows.Storage;
using Windows.System.UserProfile;
using Windows.UI.Xaml.Controls;

namespace GreenVitaUwp
{
    internal static class Ui
    {
        private static ResourceLoader strings;

        public static string Preference
        {
            get
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                return values.ContainsKey("appLanguage") ? values["appLanguage"] as string ?? "" : "";
            }
            set => ApplicationData.Current.LocalSettings.Values["appLanguage"] = value;
        }

        public static void InitializeLanguage()
        {
            var language = Preference;
            if (ApplicationLanguages.PrimaryLanguageOverride != language)
                ApplicationLanguages.PrimaryLanguageOverride = language;
        }

        public static string Text(string key)
        {
            if (strings == null) strings = ResourceLoader.GetForViewIndependentUse();
            return strings.GetString(key);
        }

        // The Xbox locale list is broader than the packaged UI translations.
        public static string SystemGameLocale(ComboBox options)
        {
            foreach (var language in GlobalizationPreferences.Languages)
            {
                var prefix = language.Split('-')[0] + "-";
                string match = null;
                foreach (ComboBoxItem item in options.Items)
                {
                    var tag = item.Tag as string;
                    if (string.Equals(tag, language, StringComparison.OrdinalIgnoreCase)) return tag;
                    if (tag == null || !tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    if (tag == "zh-TW" && (language.IndexOf("Hant", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        language.EndsWith("-HK", StringComparison.OrdinalIgnoreCase))) return tag;
                    if (match == null) match = tag;
                }
                if (match != null) return match;
            }
            return "en-US";
        }
    }
}
