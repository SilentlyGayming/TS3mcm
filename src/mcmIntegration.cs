namespace ModConfigurationMenu
{
    using global::System;
    using global::System.Collections.Generic;
    using global::System.Globalization;
    using global::System.Reflection;
    using global::System.Text;
    using global::ModConfigurationMenu.Configuration;
    using global::ModConfigurationMenu.Core;

    // The public API other mods call to declare settings in code, read values and hook into changes.
    public static class Mcm
    {
        public const int ApiVersion = 2;

        private sealed class Draft
        {
            internal string Name;
            internal readonly List<string> TabOrder = new List<string>();
            internal readonly Dictionary<string, string> TabNames = new Dictionary<string, string>();
            internal readonly Dictionary<string, StringBuilder> TabRows = new Dictionary<string, StringBuilder>();
        }

        private static readonly Dictionary<string, Draft> sUnfinishedMods = new Dictionary<string, Draft>(StringComparer.Ordinal);

        public static int GetApiVersion() { return ApiVersion; }

        public static bool RegisterModXml(string xml, out string error)
        {
            Registry.EnsureDiscovered();
            error = Registry.Register(SchemaReader.Read(xml, "script"), true);
            return error == null;
        }

        public static bool RegisterAction(string modId, string actionId, Action<string> handler)
        {
            return Registry.RegisterAction(modId, actionId, handler);
        }

        // Registers a named check that declarations can use as check:Name in VisibleIf and EnabledIf.
        public static bool RegisterCondition(string modId, string conditionId, Predicate<string> check)
        {
            return Registry.RegisterCondition(modId, conditionId, check);
        }

        public static bool BindSetting(string modId, string settingId, Converter<string, string> getter, Action<KeyValuePair<string, string>> setter)
        {
            return Registry.Bind(modId, settingId, getter, setter);
        }

        public static bool RegisterValidator(string modId, string settingId, Converter<string, string> validator)
        {
            return Registry.RegisterValidator(modId, settingId, validator);
        }

        public static bool UnregisterMod(string modId)
        {
            if (modId != null) sUnfinishedMods.Remove(modId);
            return Registry.Unregister(modId);
        }

        public static bool SubscribeChanged(string modId, Action<string> handler)
        {
            return Registry.Subscribe(modId, handler);
        }

        public static void UnsubscribeChanged(string modId, Action<string> handler)
        {
            Registry.Unsubscribe(modId, handler);
        }

        public static string GetValueText(string modId, string settingId)
        {
            SettingDef setting = Registry.FindSetting(modId, settingId);
            return setting != null && setting.HasValue ? Registry.ReadValue(setting) : null;
        }

        public static bool TryGetValue<T>(string modId, string settingId, out T value)
        {
            return ValueCodec.TryConvert<T>(GetValueText(modId, settingId), out value);
        }

        public static T GetValue<T>(string modId, string settingId, T fallback)
        {
            T value;
            return TryGetValue<T>(modId, settingId, out value) ? value : fallback;
        }

        public static bool GetBool(string modId, string settingId, bool fallback) { return GetValue<bool>(modId, settingId, fallback); }
        public static int GetInt(string modId, string settingId, int fallback) { return GetValue<int>(modId, settingId, fallback); }
        public static float GetFloat(string modId, string settingId, float fallback) { return GetValue<float>(modId, settingId, fallback); }
        public static string GetString(string modId, string settingId, string fallback) { return GetValue<string>(modId, settingId, fallback); }

        public static bool IsRegistered(string modId) { return Registry.Find(modId) != null; }

        public static bool RegisterMod(string modId, string name)
        {
            if (!SchemaReader.IsModId(modId)) return false;
            Draft draft = new Draft();
            draft.Name = name;
            sUnfinishedMods[modId] = draft;
            return true;
        }

        public static bool RegisterTab(string modId, string tabId, string name)
        {
            Draft draft;
            if (!sUnfinishedMods.TryGetValue(modId ?? "", out draft) || !SchemaReader.IsLocalId(tabId)) return false;
            bool added = !draft.TabRows.ContainsKey(tabId);
            string oldName;
            draft.TabNames.TryGetValue(tabId, out oldName);
            if (added)
            {
                draft.TabOrder.Add(tabId);
                draft.TabRows[tabId] = new StringBuilder();
            }
            draft.TabNames[tabId] = name;
            if (Publish(modId, draft)) return true;
            if (added) { draft.TabOrder.Remove(tabId); draft.TabRows.Remove(tabId); draft.TabNames.Remove(tabId); }
            else draft.TabNames[tabId] = oldName;
            return false;
        }

        // Adds one row to a code-declared mod; "attributes" is a Key=Value;... list, Options=value|name,... fills a Dropdown, and \ escapes ; , | and \.
        public static bool RegisterSetting(string modId, string tabId, string kind, string settingId, string name, string defaultValue, string attributes)
        {
            Draft draft;
            if (!sUnfinishedMods.TryGetValue(modId ?? "", out draft) || tabId == null || !draft.TabRows.ContainsKey(tabId) || !SchemaReader.IsLocalId(kind)) return false;
            StringBuilder row = new StringBuilder("<").Append(kind);
            AddAttribute(row, "ID", settingId);
            AddAttribute(row, "Name", name);
            AddAttribute(row, "Default", defaultValue);
            List<string> options = null;
            foreach (string part in Split(attributes ?? "", ';'))
            {
                if (part.Trim().Length == 0) continue;
                int equalsPosition = part.IndexOf('=');
                if (equalsPosition <= 0) return false;
                string key = part.Substring(0, equalsPosition).Trim(), value = part.Substring(equalsPosition + 1).Trim();
                if (!SchemaReader.IsLocalId(key)) return false;
                if (key == "Options") options = Split(value, ',');
                else AddAttribute(row, key, Unescape(value));
            }
            if (options == null) row.Append(" />");
            else
            {
                row.Append(">");
                foreach (string option in options)
                {
                    List<string> pair = Split(option, '|');
                    row.Append("<Option");
                    AddAttribute(row, "Value", Unescape(pair[0].Trim()));
                    if (pair.Count > 1) AddAttribute(row, "Name", Unescape(pair[1].Trim()));
                    row.Append(" />");
                }
                row.Append("</").Append(kind).Append(">");
            }
            StringBuilder rows = draft.TabRows[tabId];
            ModDef mod = Registry.Find(modId);
            if (mod == null || mod.Draft != draft) return false;
            TabDef tab = mod.FindTab(tabId);
            if (tab == null) return false;

            // Parse only the new row using the same XML reader and schema rules as a full declaration.
            string fragment = row.ToString();
            ModDef parsed = SchemaReader.Read("<ModConfiguration ID=\"" + modId + "\"><Tab ID=\"" + tabId +
                "\">" + fragment + "</Tab></ModConfiguration>", "script", mod);
            if (parsed.Rejected || parsed.Tabs.Count != 1 || parsed.Tabs[0].Items.Count != 1) return false;
            SettingDef setting = parsed.Tabs[0].Items[0];
            bool hasId = parsed.Settings.Count != 0;
            if (hasId && (mod.Settings.ContainsKey(setting.Id) || mod.Aliases.ContainsKey(setting.Id))) return false;
            foreach (string alias in setting.FormerIds)
                if (mod.Settings.ContainsKey(alias) || mod.Aliases.ContainsKey(alias)) return false;

            // Equal orders preserve insertion order. The common append case takes one comparison.
            int insertAt = tab.Items.Count;
            while (insertAt > 0 && tab.Items[insertAt - 1].Order > setting.Order) insertAt--;
            setting.Mod = mod;
            setting.Tab = tab;
            setting.Block = setting.Sequence = tab.Items.Count + 1;
            tab.Items.Insert(insertAt, setting);
            if (hasId) mod.Settings.Add(setting.Id, setting);
            foreach (string alias in setting.FormerIds) mod.Aliases.Add(alias, setting.Id);
            rows.Append(fragment);
            mod.Xml = null;
            Registry.RowAdded(setting);
            return true;
        }

        // Splits on a separator that is not escaped with a backslash; escapes stay in the parts until Unescape.
        private static List<string> Split(string text, char separator)
        {
            List<string> parts = new List<string>();
            int start = 0;
            for (int index = 0; index < text.Length; index++)
            {
                if (text[index] == '\\') index++;
                else if (text[index] == separator) { parts.Add(text.Substring(start, index - start)); start = index + 1; }
            }
            parts.Add(text.Substring(start));
            return parts;
        }

        private static string Unescape(string text)
        {
            StringBuilder builder = new StringBuilder(text.Length);
            for (int index = 0; index < text.Length; index++)
            {
                if (text[index] == '\\' && index + 1 < text.Length) index++;
                builder.Append(text[index]);
            }
            return builder.ToString();
        }

        private static bool Publish(string modId, Draft draft)
        {
            StringBuilder xml = new StringBuilder("<ModConfiguration SchemaVersion=\"1\"");
            AddAttribute(xml, "ID", modId);
            AddAttribute(xml, "Name", draft.Name);
            xml.Append(">");
            foreach (string tabId in draft.TabOrder)
            {
                xml.Append("<Tab");
                AddAttribute(xml, "ID", tabId);
                AddAttribute(xml, "Name", draft.TabNames[tabId]);
                xml.Append(">").Append(draft.TabRows[tabId].ToString()).Append("</Tab>");
            }
            xml.Append("</ModConfiguration>");
            Registry.EnsureDiscovered();
            ModDef mod = SchemaReader.Read(xml.ToString(), "script");
            mod.Draft = draft;
            return !mod.Rejected && Registry.Register(mod, true) == null;
        }

        private static void AddAttribute(StringBuilder builder, string name, string value)
        {
            if (value == null) return;
            builder.Append(' ').Append(name).Append("=\"")
                .Append(value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;")).Append('"');
        }
    }

    // Links a declared setting to a public static field or property of another mod, so that mod needs no MCM code.
    internal static class ExternalAdapter
    {
        private static readonly string[] Denied = { "mscorlib", "System", "System.Xml", "System.Core", "ScriptCore", "SimIFace", "UI",
            "Sims3GameplaySystems", "Sims3GameplayObjects", "Sims3Metadata", "Sims3StoreObjects", "ModConfigurationMenu" };
        private static readonly Dictionary<string, Binding> sLinkedSettings = new Dictionary<string, Binding>(StringComparer.Ordinal);

        // True for the game's, the runtime's and MCM's own assemblies, which declarations may not change.
        internal static bool IsDenied(string assembly)
        {
            return Array.IndexOf(Denied, assembly) >= 0 || assembly.StartsWith("Sims3StoreObjects", StringComparison.Ordinal);
        }

        internal static Binding Resolve(SettingDef setting)
        {
            Binding binding;
            if (!sLinkedSettings.TryGetValue(setting.Key, out binding)) sLinkedSettings[setting.Key] = binding = Create(setting);
            return binding;
        }

        // Drops the links of a replaced or removed declaration.
        internal static void Forget(ModDef mod)
        {
            foreach (SettingDef setting in mod.Settings.Values) sLinkedSettings.Remove(setting.Key);
        }

        // Tries again the links that failed, for mods whose code was not ready earlier.
        internal static void RetryMissing()
        {
            foreach (string key in new List<string>(sLinkedSettings.Keys))
                if (sLinkedSettings[key] == null) sLinkedSettings.Remove(key);
        }

        private static Binding Create(SettingDef setting)
        {
            Type type = null;
            foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
                if (loaded.GetName().Name == setting.AdapterAssembly) { type = loaded.GetType(setting.AdapterType, false); break; }
            if (type == null || !(type.IsPublic || type.IsNestedPublic)) return null;

            const BindingFlags Flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
            FieldInfo field = type.GetField(setting.AdapterMember, Flags);
            PropertyInfo property = field == null ? type.GetProperty(setting.AdapterMember, Flags) : null;
            Type valueType;
            if (field != null && !field.IsLiteral && !field.IsInitOnly) valueType = field.FieldType;
            else if (property != null && property.CanRead && property.CanWrite && property.GetIndexParameters().Length == 0
                && property.GetGetMethod(false) != null && property.GetSetMethod(false) != null) valueType = property.PropertyType;
            else return null;
            if (!Allowed(setting, valueType)) return null;

            Binding binding = new Binding();
            binding.Getter = delegate(string id)
            {
                return ToText(field != null ? field.GetValue(null) : property.GetValue(null, null), valueType);
            };
            binding.Setter = delegate(KeyValuePair<string, string> change)
            {
                object value = FromText(change.Value, valueType);
                if (field != null) field.SetValue(null, value);
                else property.SetValue(null, value, null);
            };
            return binding;
        }

        // True when every value the setting can take fits the member's type exactly.
        private static bool Allowed(SettingDef setting, Type targetType)
        {
            switch (setting.Kind)
            {
                case SettingKind.Toggle: return targetType == typeof(bool);
                case SettingKind.Integer:
                    if (targetType == typeof(long)) return true;
                    if (targetType == typeof(int)) return FitsNumberRange(setting, int.MinValue, int.MaxValue);
                    if (targetType == typeof(short)) return FitsNumberRange(setting, short.MinValue, short.MaxValue);
                    if (targetType == typeof(byte)) return FitsNumberRange(setting, byte.MinValue, byte.MaxValue);
                    return targetType == typeof(uint) && FitsNumberRange(setting, uint.MinValue, uint.MaxValue);
                case SettingKind.Slider:
                case SettingKind.Decimal:
                    if (targetType == typeof(float) || targetType == typeof(double)) return true;
                    return targetType == typeof(int) && setting.Decimals == 0 && setting.Step == Math.Floor(setting.Step)
                        && setting.Min == Math.Floor(setting.Min) && setting.Max == Math.Floor(setting.Max) && FitsNumberRange(setting, int.MinValue, int.MaxValue);
                case SettingKind.Text: return targetType == typeof(string);
                case SettingKind.Dropdown:
                    if (targetType == typeof(string)) return true;
                    if (targetType != typeof(int) && !targetType.IsEnum) return false;
                    foreach (OptionDef option in setting.Options)
                    {
                        object value = null;
                        Type type = targetType;
                        if (!Safe.Run(delegate { value = FromText(option.Value, type); }) || value == null) return false;
                    }
                    return true;
            }
            return false;
        }

        private static bool FitsNumberRange(SettingDef setting, double min, double max)
        {
            return setting.Min >= min && setting.Max <= max;
        }

        private static string ToText(object raw, Type targetType)
        {
            if (raw == null) return targetType == typeof(string) ? "" : null;
            if (targetType == typeof(bool)) return (bool)raw ? "true" : "false";
            if (targetType == typeof(float)) return ((float)raw).ToString("R", CultureInfo.InvariantCulture);
            if (targetType == typeof(double)) return ((double)raw).ToString("R", CultureInfo.InvariantCulture);
            IFormattable formattable = raw as IFormattable;
            return formattable != null && !targetType.IsEnum ? formattable.ToString(null, CultureInfo.InvariantCulture) : raw.ToString();
        }

        private static object FromText(string text, Type targetType)
        {
            if (targetType == typeof(string)) return text;
            if (targetType == typeof(bool)) return text == "true";
            if (targetType.IsEnum) return Enum.Parse(targetType, text, false);
            if (targetType == typeof(float)) return (float)double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (targetType == typeof(double)) return double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (targetType == typeof(int)) return int.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
            return Convert.ChangeType(long.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture), targetType, CultureInfo.InvariantCulture);
        }
    }
}
