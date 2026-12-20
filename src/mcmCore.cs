namespace ModConfigurationMenu.Core
{
    using global::System;
    using global::System.Collections.Generic;
    using global::System.Globalization;
    using global::Sims3.SimIFace;
    using global::Sims3.SimIFace.CAS;
    using global::ModConfigurationMenu.Configuration;

    internal delegate void McmAction();

    internal sealed class Binding
    {
        internal Converter<string, string> Getter;
        internal Action<KeyValuePair<string, string>> Setter;
    }

    // Runs code from the game's events and from other mods so one failure cannot break the menu or the game.
    internal static class Safe
    {
        internal static bool Run(McmAction action)
        {
            try { action(); return true; }
            catch (Exception error)
            {
                if (error is ResetException) throw;
                for (Exception inner = error.InnerException; inner != null; inner = inner.InnerException)
                    if (inner is ResetException) throw inner;
                return false;
            }
        }
    }

    internal static class Registry
    {
        internal const uint DeclarationType = 0x0333406C;
        internal const uint DeclarationGroup = 0x004D434D;

        private static readonly Dictionary<string, ModDef> sMods = new Dictionary<string, ModDef>(StringComparer.Ordinal);
        private static readonly List<ModDef> sRejected = new List<ModDef>();
        private static readonly Dictionary<string, Binding> sBindings = new Dictionary<string, Binding>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Action<string>> sActions = new Dictionary<string, Action<string>>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Converter<string, string>> sValidators = new Dictionary<string, Converter<string, string>>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Predicate<string>> sConditions = new Dictionary<string, Predicate<string>>(StringComparer.Ordinal);
        private static readonly Dictionary<string, List<Action<string>>> sSubscribers = new Dictionary<string, List<Action<string>>>(StringComparer.Ordinal);
        private static readonly Dictionary<string, bool> sBusy = new Dictionary<string, bool>(StringComparer.Ordinal);
        private static readonly Dictionary<string, bool> sPacks = new Dictionary<string, bool>(StringComparer.Ordinal);
        private static List<ModDef> sModList;
        private static int sModListVersion = -1;
        private static bool sDiscovered;

        internal static int Version;

        // Reads the declarations in installed packages the first time anything needs them, then applies kept values.
        internal static void EnsureDiscovered()
        {
            if (sDiscovered) return;
            DiscoverDeclarations();
            ApplyAllStored(true);
        }

        // World startup already applies values once after hydration.
        internal static void DiscoverForWorld()
        {
            if (!sDiscovered) DiscoverDeclarations();
        }

        // All declarations, rejected ones included, sorted by localized name ignoring case.
        internal static List<ModDef> Listed()
        {
            EnsureDiscovered();
            if (sModList != null && sModListVersion == Version) return sModList;
            List<ModDef> list = new List<ModDef>(sMods.Values);
            list.AddRange(sRejected);
            Dictionary<ModDef, string> names = new Dictionary<ModDef, string>();
            foreach (ModDef mod in list) names[mod] = McmText.ModName(mod);
            list.Sort(delegate(ModDef left, ModDef right)
            {
                int order = McmText.CompareIgnoringCase(names[left], names[right]);
                return order != 0 ? order : string.CompareOrdinal(left.Id ?? left.Source, right.Id ?? right.Source);
            });
            sModListVersion = Version;
            return sModList = list;
        }

        internal static List<ModDef> Accepted()
        {
            List<ModDef> list = new List<ModDef>();
            foreach (ModDef mod in Listed()) if (!mod.Rejected && mod.Id != null && sMods.ContainsKey(mod.Id)) list.Add(mod);
            return list;
        }

        internal static ModDef Find(string modId)
        {
            EnsureDiscovered();
            ModDef mod;
            return modId != null && sMods.TryGetValue(modId, out mod) && !mod.Rejected ? mod : null;
        }

        internal static SettingDef FindSetting(string modId, string settingId)
        {
            ModDef mod = Find(modId);
            SettingDef setting;
            return mod != null && settingId != null && mod.Settings.TryGetValue(settingId, out setting) ? setting : null;
        }

        // True while the setting still belongs to the registered declaration it was read from.
        internal static bool IsCurrent(SettingDef setting)
        {
            ModDef mod;
            return setting.Mod.Id != null && sMods.TryGetValue(setting.Mod.Id, out mod) && mod == setting.Mod && !mod.Rejected;
        }

        // Adds a declaration; package declarations come first, and a working declaration is never replaced by a broken or unrelated one.
        internal static string Register(ModDef mod, bool apply)
        {
            string errors = mod.Rejected ? string.Join("; ", mod.Errors.ToArray()) : null;
            bool xml = mod.Source.StartsWith("xml ", StringComparison.Ordinal);
            if (!SchemaReader.IsModId(mod.Id))
            {
                if (xml) { sRejected.Add(mod); Version++; }
                return errors ?? "missing or invalid mod ID";
            }
            ModDef existing;
            if (sMods.TryGetValue(mod.Id, out existing))
            {
                string conflict = null;
                if (xml || existing.Source.StartsWith("xml ", StringComparison.Ordinal)) conflict = "mod ID '" + mod.Id + "' is already declared by " + existing.Source;
                else if (!existing.Rejected && mod.Rejected) return errors;
                else if (!existing.Rejected && mod.Draft == null && mod.Xml == existing.Xml) return null;
                else if (!existing.Rejected && (mod.Draft == null || mod.Draft != existing.Draft)) conflict = "mod ID '" + mod.Id + "' is already registered; call UnregisterMod first";
                if (conflict != null)
                {
                    if (xml)
                    {
                        mod.Errors.Add(conflict);
                        sRejected.Add(mod);
                        Version++;
                    }
                    return conflict;
                }
                ExternalAdapter.Forget(existing);
            }
            sMods[mod.Id] = mod;
            Version++;
            if (apply && !mod.Rejected)
            {
                bool changed = false;
                foreach (SettingDef setting in new List<SettingDef>(mod.Settings.Values)) changed |= ApplySavedValue(setting, true);
                if (changed) SettingsStore.Persist();
            }
            return errors;
        }

        internal static void RowAdded(SettingDef setting)
        {
            Version++;
            if (setting.HasValue && ApplySavedValue(setting, true)) SettingsStore.Persist();
        }

        // Removes a declaration made in code and every hook registered under the mod ID; package declarations keep their entry.
        internal static bool Unregister(string modId)
        {
            if (modId == null) return false;
            ModDef mod;
            bool removed = sMods.TryGetValue(modId, out mod) && !mod.Source.StartsWith("xml ", StringComparison.Ordinal) && sMods.Remove(modId);
            if (removed) { ExternalAdapter.Forget(mod); Version++; }
            string prefix = modId + "\u001f";
            RemovePrefix(sBindings, prefix);
            RemovePrefix(sActions, prefix);
            RemovePrefix(sValidators, prefix);
            RemovePrefix(sConditions, prefix);
            sSubscribers.Remove(modId);
            return removed;
        }

        private static void RemovePrefix<T>(Dictionary<string, T> table, string prefix)
        {
            foreach (string key in new List<string>(table.Keys))
                if (key.StartsWith(prefix, StringComparison.Ordinal)) table.Remove(key);
        }

        internal static bool Bind(string modId, string settingId, Converter<string, string> getter, Action<KeyValuePair<string, string>> setter)
        {
            if (!SchemaReader.IsModId(modId) || !SchemaReader.IsLocalId(settingId) || getter == null || setter == null) return false;
            Binding binding = new Binding();
            binding.Getter = getter;
            binding.Setter = setter;
            sBindings[SettingsStore.MakeKey(modId, settingId)] = binding;
            SettingDef setting = FindSetting(modId, settingId);
            if (setting != null && ApplySavedValue(setting, true)) SettingsStore.Persist();
            return true;
        }

        // True when MCM can keep a value for the setting now: its own settings, bound ones, and save settings edited at the main menu.
        internal static bool CanStore(SettingDef setting)
        {
            return setting.Owner == SettingOwner.Mcm || (setting.Scope == SettingScope.Save && !SettingsStore.WorldLoaded) || BindingFor(setting) != null;
        }

        // Applies kept values to every accepted declaration; runs after discovery and once a world has finished loading.
        internal static void ApplyAllStored(bool notify)
        {
            bool changed = false;
            foreach (ModDef mod in Accepted())
                foreach (SettingDef setting in new List<SettingDef>(mod.Settings.Values)) changed |= ApplySavedValue(setting, notify);
            if (changed) SettingsStore.Persist();
        }

        // Delivers a main menu change to the loaded world, or gives the owning mod the value MCM keeps; returns true when a change was delivered.
        private static bool ApplySavedValue(SettingDef setting, bool notify)
        {
            if (!setting.HasValue || setting.ReadOnly || setting.Scope == SettingScope.Session) return false;
            if (setting.Scope == SettingScope.Save && !SettingsStore.WorldLoaded) return false;
            string profile = SettingsStore.ProfileValue(setting);
            string delivery = profile == null && setting.Scope == SettingScope.Save ? SettingsStore.Deliverable(setting) : null;
            string value = profile ?? delivery ?? (setting.Owner == SettingOwner.Mcm ? null : SettingsStore.SavedValue(setting));
            string current, problem;
            if (value == null || !Validate(setting, value, out problem)) return false;
            if (setting.Owner != SettingOwner.Mcm)
            {
                if (!TryRead(setting, out current)) return false;
                if (current != value)
                {
                    if (!SendValueToMod(setting, value, out problem)) return false;
                    if (notify) NotifyChanged(setting.Mod.Id, setting.Id);
                }
            }
            if (delivery == null && (profile == null || SettingsStore.SavedValue(setting) == value)) return false;
            SettingsStore.Write(setting, value);
            if (delivery != null) SettingsStore.MarkDelivered(setting);
            if (notify && setting.Owner == SettingOwner.Mcm) NotifyChanged(setting.Mod.Id, setting.Id);
            return true;
        }

        // Called while the game writes a save: MCM's save copies of other mods' settings take their live values.
        internal static void OnWorldSaving()
        {
            string value;
            foreach (ModDef mod in Accepted())
                foreach (SettingDef setting in new List<SettingDef>(mod.Settings.Values))
                    if (setting.HasValue && setting.Scope == SettingScope.Save && setting.Owner != SettingOwner.Mcm && TryRead(setting, out value))
                        SettingsStore.Refresh(setting, value);
            SettingsStore.OnWorldSaving();
        }

        internal static Binding BindingFor(SettingDef setting)
        {
            Binding binding;
            if (sBindings.TryGetValue(setting.Key, out binding)) return binding;
            return setting.Owner == SettingOwner.External ? ExternalAdapter.Resolve(setting) : null;
        }

        // Reads the owning mod's current value; false when it has no binding, its getter fails or it returns an invalid value.
        internal static bool TryRead(SettingDef setting, out string value)
        {
            value = null;
            Binding binding = BindingFor(setting);
            string raw = null, problem;
            if (binding == null || sBusy.ContainsKey(setting.Key) || !Safe.Run(delegate { raw = binding.Getter(setting.Id); })) return false;
            return ValueCodec.TryCleanValue(setting, raw, out value, out problem);
        }

        // Gives the owning mod a new value, once at a time per setting; an external field must read back the value it was given.
        internal static bool SendValueToMod(SettingDef setting, string value, out string problem)
        {
            problem = McmText.Ui("ModRefused", "the mod did not accept the new value");
            Binding binding = BindingFor(setting);
            if (binding == null || sBusy.ContainsKey(setting.Key)) return false;
            sBusy[setting.Key] = true;
            try
            {
                if (!Safe.Run(delegate { binding.Setter(new KeyValuePair<string, string>(setting.Id, value)); })) return false;
            }
            finally { sBusy.Remove(setting.Key); }
            string back;
            if (setting.Owner == SettingOwner.External && (!TryRead(setting, out back) || back != value)) return false;
            problem = null;
            return true;
        }

        internal static bool RegisterAction(string modId, string actionId, Action<string> handler)
        {
            if (!SchemaReader.IsModId(modId) || !SchemaReader.IsLocalId(actionId) || handler == null) return false;
            sActions[SettingsStore.MakeKey(modId, actionId)] = handler;
            return true;
        }

        internal static bool RegisterValidator(string modId, string settingId, Converter<string, string> validator)
        {
            if (!SchemaReader.IsModId(modId) || !SchemaReader.IsLocalId(settingId)) return false;
            string key = SettingsStore.MakeKey(modId, settingId);
            if (validator == null) sValidators.Remove(key); else sValidators[key] = validator;
            return true;
        }

        internal static bool Validate(SettingDef setting, string cleanValue, out string problem)
        {
            string result = null;
            Converter<string, string> validator;
            if (sValidators.TryGetValue(setting.Key, out validator)
                && !Safe.Run(delegate { result = validator(cleanValue); }))
                result = McmText.Ui("ValidatorFailed", "the mod could not check this value");
            problem = result;
            return problem == null;
        }

        internal static bool RegisterCondition(string modId, string conditionId, Predicate<string> check)
        {
            if (!SchemaReader.IsModId(modId) || !SchemaReader.IsLocalId(conditionId)) return false;
            string key = SettingsStore.MakeKey(modId, conditionId);
            if (check == null) sConditions.Remove(key); else sConditions[key] = check;
            return true;
        }

        // Answers a pack:, mod: or check: requirement: "true" or "false", or the other mod's version.
        internal static string Requirement(ModDef owner, string id)
        {
            int colon = id.IndexOf(':');
            string kind = id.Substring(0, colon), name = id.Substring(colon + 1);
            bool met = false;
            if (kind == "mod")
            {
                ModDef other = Find(name);
                return other == null ? null : other.Version ?? "0";
            }
            if (kind == "pack")
            {
                ProductVersion pack;
                if (!sPacks.TryGetValue(name, out met))
                {
                    if (Condition.TryPack(name, out pack)) Safe.Run(delegate { met = GameUtils.IsInstalled(pack); });
                    sPacks[name] = met;
                }
            }
            else
            {
                Predicate<string> check;
                if (sConditions.TryGetValue(SettingsStore.MakeKey(owner.Id, name), out check)) Safe.Run(delegate { met = check(name); });
            }
            return met ? "true" : "false";
        }

        internal static Action<string> ActionFor(SettingDef setting)
        {
            Action<string> handler;
            return setting.ActionId != null && sActions.TryGetValue(SettingsStore.MakeKey(setting.Mod.Id, setting.ActionId), out handler) ? handler : null;
        }

        internal static bool Subscribe(string modId, Action<string> handler)
        {
            if (!SchemaReader.IsModId(modId) || handler == null) return false;
            List<Action<string>> list;
            if (!sSubscribers.TryGetValue(modId, out list)) sSubscribers[modId] = list = new List<Action<string>>();
            if (!list.Contains(handler)) list.Add(handler);
            return true;
        }

        internal static void Unsubscribe(string modId, Action<string> handler)
        {
            List<Action<string>> list;
            if (modId != null && sSubscribers.TryGetValue(modId, out list)) list.Remove(handler);
        }

        internal static void NotifyChanged(string modId, string settingId)
        {
            List<Action<string>> list;
            if (!sSubscribers.TryGetValue(modId, out list) || Find(modId) == null) return;
            foreach (Action<string> handler in list.ToArray()) Safe.Run(delegate { handler(settingId); });
        }

        internal static void NotifyAllLoaded()
        {
            foreach (string modId in new List<string>(sSubscribers.Keys)) NotifyChanged(modId, "*");
        }

        // The value other mods read: a main menu change for save settings, MCM's value, or the owning mod's, falling back to MCM's copy.
        internal static string ReadValue(SettingDef setting)
        {
            string value;
            return TryReadValue(setting, out value) ? value : SettingsStore.SavedValue(setting) ?? setting.Default;
        }

        internal static bool TryReadValue(SettingDef setting, out string value)
        {
            if (setting.Scope == SettingScope.Save && !SettingsStore.WorldLoaded) value = SettingsStore.ProfileValue(setting) ?? SettingsStore.Pending(setting) ?? setting.Default;
            else if (setting.Owner == SettingOwner.Mcm) value = SettingsStore.Read(setting);
            else return TryRead(setting, out value);
            return true;
        }

        // Reads every declaration in MCM's group; one stored under its own ID's hash wins over any copy of that ID.
        private static void DiscoverDeclarations()
        {
            sDiscovered = true;
            List<ResourceKey> keys = new List<ResourceKey>();
            Safe.Run(delegate
            {
                foreach (ResourceKey key in new KeySearch(DeclarationType))
                    if (key.GroupId == DeclarationGroup) keys.Add(key);
            });
            keys.Sort(delegate(ResourceKey left, ResourceKey right) { return left.InstanceId.CompareTo(right.InstanceId); });
            List<ModDef> others = new List<ModDef>();
            foreach (ResourceKey key in keys)
            {
                string source = "xml " + key.TypeId.ToString("X8") + ":" + key.GroupId.ToString("X8") + ":" + key.InstanceId.ToString("X16");
                ModDef mod = null;
                ResourceKey current = key;
                if (!Safe.Run(delegate { mod = SchemaReader.Read(Simulator.LoadXMLString(current), source); }))
                {
                    mod = new ModDef();
                    mod.Source = source;
                    mod.Errors.Add("could not read the resource");
                }
                if (mod.Id != null && key.InstanceId == ResourceUtils.HashString64(mod.Id)) Register(mod, false);
                else others.Add(mod);
            }
            foreach (ModDef mod in others) Register(mod, false);
        }
    }

    internal static class McmText
    {
        internal const string Prefix = "ModConfigurationMenu/UI:";

        internal static string Get(string key, string fallback)
        {
            string text;
            if (!string.IsNullOrEmpty(key) && StringTable.GetLocalizedString(key, out text) && !string.IsNullOrEmpty(text)) return text;
            return fallback ?? key ?? "";
        }

        internal static string Ui(string name, string english) { return Get(Prefix + name, english); }

        internal static string ModName(ModDef mod) { return Get(mod.NameKey, mod.Name ?? mod.Id ?? Ui("UnnamedMod", "Unnamed declaration")); }

        internal static string TabName(TabDef tab) { return Get(tab.NameKey, tab.Name ?? tab.Id); }

        internal static string Name(SettingDef setting) { return Get(setting.NameKey, setting.Name ?? setting.Id ?? ""); }

        internal static string Units(SettingDef setting) { return Get(setting.UnitsKey, setting.Units); }

        internal static string Option(OptionDef option) { return Get(option.NameKey, option.Name ?? option.Value); }

        internal static string Description(SettingDef setting)
        {
            return setting.Description == null && setting.DescriptionKey == null ? "" : Get(setting.DescriptionKey, setting.Description);
        }

        internal static char Lowercase(char character)
        {
            if (character < 128) return character >= 'A' && character <= 'Z' ? (char)(character + 32) : character;
            return char.ToLowerInvariant(character);
        }

        // Case-insensitive search with MCM's own folding, because the game's native ignore-case compare is unreliable.
        internal static bool ContainsIgnoringCase(string text, string part)
        {
            if (string.IsNullOrEmpty(part)) return true;
            if (text == null) return false;
            for (int start = 0; start <= text.Length - part.Length; start++)
            {
                int index = 0;
                while (index < part.Length && Lowercase(text[start + index]) == Lowercase(part[index])) index++;
                if (index == part.Length) return true;
            }
            return false;
        }

        internal static int CompareIgnoringCase(string left, string right)
        {
            int shorterLength = Math.Min(left.Length, right.Length);
            for (int index = 0; index < shorterLength; index++)
            {
                int difference = Lowercase(left[index]) - Lowercase(right[index]);
                if (difference != 0) return difference;
            }
            return left.Length != right.Length ? left.Length - right.Length : string.CompareOrdinal(left, right);
        }
    }

    internal static class McmSelf
    {
        internal const string ModId = "ModConfigurationMenu";

        internal static bool RememberLastMod { get { return Mcm.GetBool(ModId, "RememberLastMod", true); } }

        // Fits the Menu Position slider to the open options menu and returns the chosen row, counted from 1.
        internal static int MenuPosition(int rows, int afterOptions)
        {
            SettingDef setting = Registry.FindSetting(ModId, "MenuPosition");
            if (setting == null) return afterOptions;
            setting.Max = rows;
            setting.Default = afterOptions.ToString(CultureInfo.InvariantCulture);
            return Math.Max(1, Math.Min(rows, Mcm.GetInt(ModId, "MenuPosition", afterOptions)));
        }

        // Widens the Menu Position slider to rows another mod added to the options menu after MCM's row.
        internal static void CountMenuRows(int rows)
        {
            SettingDef setting = Registry.FindSetting(ModId, "MenuPosition");
            if (setting != null && rows > setting.Max) setting.Max = rows;
        }

        internal static bool SortDescending
        {
            get { return SettingsStore.ReadState(ModId, "SortOrder") == "descending"; }
            set { SettingsStore.WriteState(ModId, "SortOrder", value ? "descending" : null); }
        }

        internal static string LastMod
        {
            get { return SettingsStore.ReadState(ModId, "LastMod"); }
            set { SettingsStore.WriteState(ModId, "LastMod", value); }
        }
    }
}
