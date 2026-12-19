namespace ModConfigurationMenu.Configuration
{
    using global::System;
    using global::System.Collections.Generic;
    using global::System.Globalization;
    using global::System.IO;
    using global::System.Text;
    using global::System.Xml;
    using global::Sims3.SimIFace;
    using global::ModConfigurationMenu.Core;

    public enum SettingKind { Toggle, Slider, Integer, Decimal, Dropdown, Text, Label, Header, Separator, Button, List, Page }

    public enum SettingScope { Global, Save, Session }

    public enum SettingOwner { Mcm, Mod, External }

    internal enum SettingRequires { None, Reload, Restart }

    internal sealed class OptionDef
    {
        internal string Value;
        internal string Name;
        internal string NameKey;
    }

    internal sealed class SettingDef
    {
        internal ModDef Mod;
        internal TabDef Tab;
        internal string Id;
        internal SettingKind Kind;
        internal string Name, NameKey, Units, UnitsKey, Description, DescriptionKey;
        internal string Default;
        internal double Min, Max, Step;
        internal int Decimals;
        internal int MaxLength = 128;
        internal int MaxItems = 50;
        internal SettingScope Scope = SettingScope.Global;
        internal SettingOwner Owner = SettingOwner.Mcm;
        internal bool ReadOnly, Confirm, ApplyImmediately, Percent;
        internal SettingRequires Requires;
        internal string ActionId;
        internal string AdapterAssembly, AdapterType, AdapterMember;
        internal Condition VisibleIf, EnabledIf;
        internal int Order, Sequence, Block, Inner;
        internal readonly List<string> FormerIds = new List<string>();
        internal readonly List<OptionDef> Options = new List<OptionDef>();
        internal readonly List<SettingDef> Children = new List<SettingDef>();
        private string mKey;

        internal bool HasValue
        {
            get
            {
                return Kind == SettingKind.Toggle || Kind == SettingKind.Slider || Kind == SettingKind.Integer
                    || Kind == SettingKind.Decimal || Kind == SettingKind.Dropdown || Kind == SettingKind.Text
                    || Kind == SettingKind.List;
            }
        }

        internal string Key { get { return mKey ?? (mKey = SettingsStore.MakeKey(Mod.Id, Id)); } }
    }

    internal sealed class TabDef
    {
        internal ModDef Mod;
        internal string Id, Name, NameKey;
        internal int Order, Sequence;
        internal Condition VisibleIf, EnabledIf;
        internal readonly List<SettingDef> Items = new List<SettingDef>();

        internal List<SettingDef> AllRows()
        {
            List<SettingDef> all = new List<SettingDef>();
            CollectRows(Items, all);
            return all;
        }

        private static void CollectRows(List<SettingDef> rows, List<SettingDef> into)
        {
            foreach (SettingDef setting in rows)
            {
                into.Add(setting);
                if (setting.Kind == SettingKind.Page) CollectRows(setting.Children, into);
            }
        }
    }

    internal sealed class ModDef
    {
        internal string Id, Name, NameKey, Description, DescriptionKey, Version, Icon;
        internal string Source, Xml;
        internal object Draft;
        internal readonly Dictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        internal Condition VisibleIf, EnabledIf;
        internal readonly List<TabDef> Tabs = new List<TabDef>();
        internal readonly Dictionary<string, SettingDef> Settings = new Dictionary<string, SettingDef>(StringComparer.Ordinal);
        internal readonly List<string> Errors = new List<string>();
        internal bool Rejected { get { return Errors.Count > 0; } }

        internal TabDef FindTab(string id)
        {
            foreach (TabDef tab in Tabs) if (string.Equals(tab.Id, id, StringComparison.Ordinal)) return tab;
            return null;
        }

        internal void SortTabs()
        {
            Tabs.Sort(delegate(TabDef left, TabDef right)
            {
                int order = left.Order.CompareTo(right.Order);
                return order != 0 ? order : left.Sequence.CompareTo(right.Sequence);
            });
            foreach (TabDef tab in Tabs) SortRows(tab.Items);
        }

        // Sorts rows by Order, keeping each category together with its rows ordered inside it.
        private static void SortRows(List<SettingDef> rows)
        {
            rows.Sort(delegate(SettingDef left, SettingDef right)
            {
                int order = left.Order.CompareTo(right.Order);
                if (order == 0) order = left.Block.CompareTo(right.Block);
                if (order == 0) order = left.Inner.CompareTo(right.Inner);
                return order != 0 ? order : left.Sequence.CompareTo(right.Sequence);
            });
            foreach (SettingDef setting in rows) if (setting.Kind == SettingKind.Page) SortRows(setting.Children);
        }

        internal List<SettingDef> AllRows()
        {
            List<SettingDef> all = new List<SettingDef>();
            foreach (TabDef tab in Tabs) all.AddRange(tab.AllRows());
            return all;
        }
    }

    // A declared condition: settings joined by & and |, with = != < > <= >= and the pack:, mod: and check: requirements.
    internal sealed class Condition
    {
        private sealed class Atom
        {
            internal string Id, Op, Value;
            internal bool Negate;
        }

        private static readonly string[] Operators = { "!=", "<=", ">=", "=", "<", ">" };
        private readonly List<List<Atom>> mAlternatives = new List<List<Atom>>();
        internal readonly List<string> References = new List<string>();
        internal string Text;

        internal static Condition Parse(string text, out string problem)
        {
            problem = null;
            Condition condition = new Condition();
            condition.Text = text;
            foreach (string termText in text.Split('|'))
            {
                List<Atom> term = new List<Atom>();
                foreach (string atomText in termText.Split('&'))
                {
                    string reference = atomText.Trim();
                    Atom atom = new Atom();
                    foreach (string comparison in Operators)
                    {
                        int operatorPosition = reference.IndexOf(comparison, StringComparison.Ordinal);
                        if (operatorPosition <= 0) continue;
                        atom.Op = comparison;
                        atom.Value = reference.Substring(operatorPosition + comparison.Length).Trim();
                        reference = reference.Substring(0, operatorPosition).Trim();
                        break;
                    }
                    if (atom.Op == null && reference.StartsWith("!")) { atom.Negate = true; reference = reference.Substring(1).Trim(); }
                    atom.Id = reference;
                    if (!IsReference(reference)) { problem = "'" + atomText.Trim() + "' is not a valid condition"; return null; }
                    term.Add(atom);
                    if (reference.IndexOf(':') < 0 && !condition.References.Contains(reference)) condition.References.Add(reference);
                }
                condition.mAlternatives.Add(term);
            }
            return condition;
        }

        // Combines two conditions so both must hold, for rows inside a category that has its own condition.
        internal static Condition And(Condition left, Condition right)
        {
            if (left == null || right == null) return left ?? right;
            Condition both = new Condition();
            both.Text = left.Text + " & " + right.Text;
            foreach (List<Atom> leftGroup in left.mAlternatives)
                foreach (List<Atom> rightGroup in right.mAlternatives)
                {
                    List<Atom> term = new List<Atom>(leftGroup);
                    term.AddRange(rightGroup);
                    both.mAlternatives.Add(term);
                }
            foreach (string id in left.References) if (!both.References.Contains(id)) both.References.Add(id);
            foreach (string id in right.References) if (!both.References.Contains(id)) both.References.Add(id);
            return both;
        }

        private static bool IsReference(string id)
        {
            int colon = id.IndexOf(':');
            if (colon < 0) return SchemaReader.IsLocalId(id);
            string kind = id.Substring(0, colon), name = id.Substring(colon + 1);
            ProductVersion pack;
            if (kind == "mod") return SchemaReader.IsModId(name);
            if (kind == "pack") return TryPack(name, out pack);
            return kind == "check" && SchemaReader.IsLocalId(name);
        }

        // Finds a single pack (BaseGame, EPn or SPn) by its ProductVersion name, ignoring case with MCM's own folding.
        internal static bool TryPack(string name, out ProductVersion pack)
        {
            pack = default(ProductVersion);
            foreach (string known in Enum.GetNames(typeof(ProductVersion)))
            {
                if (known.Length != name.Length || !McmText.ContainsIgnoringCase(known, name)) continue;
                pack = (ProductVersion)Enum.Parse(typeof(ProductVersion), known);
                return pack != 0 && ((uint)pack & ((uint)pack - 1)) == 0;
            }
            return false;
        }

        internal bool Evaluate(Converter<string, string> valueOf)
        {
            foreach (List<Atom> term in mAlternatives)
            {
                bool all = true;
                foreach (Atom atom in term)
                {
                    string value = valueOf(atom.Id);
                    bool version = atom.Id.StartsWith("mod:");
                    bool result = atom.Op != null ? Matches(value, atom.Op, atom.Value, version) : version ? value != null : value == "true";
                    if (atom.Negate) result = !result;
                    if (!result) { all = false; break; }
                }
                if (all) return true;
            }
            return false;
        }

        private static bool Matches(string value, string comparison, string expected, bool version)
        {
            if (value == null) return comparison == "!=";
            int order;
            if (string.Equals(value, expected, StringComparison.OrdinalIgnoreCase)) order = 0;
            else if (!TryCompare(value, expected, version, out order)) return comparison == "!=";
            switch (comparison)
            {
                case "=": return order == 0;
                case "!=": return order != 0;
                case "<": return order < 0;
                case ">": return order > 0;
                case "<=": return order <= 0;
                default: return order >= 0;
            }
        }

        // Compares numbers, or dotted versions part by part.
        private static bool TryCompare(string left, string right, bool version, out int result)
        {
            result = 0;
            if (!version)
            {
                double leftNumber, rightNumber;
                if (!ValueCodec.TryDouble(left, out leftNumber) || !ValueCodec.TryDouble(right, out rightNumber)) return false;
                result = Math.Abs(leftNumber - rightNumber) < 1e-9 ? 0 : leftNumber.CompareTo(rightNumber);
                return true;
            }
            string[] leftParts = left.Split('.'), rightParts = right.Split('.');
            for (int index = 0; index < Math.Max(leftParts.Length, rightParts.Length); index++)
            {
                long leftNumber = 0, rightNumber = 0;
                if ((index < leftParts.Length && !ValueCodec.TryLong(leftParts[index], out leftNumber)) || (index < rightParts.Length && !ValueCodec.TryLong(rightParts[index], out rightNumber))) return false;
                if (leftNumber != rightNumber) { result = leftNumber.CompareTo(rightNumber); return true; }
            }
            return true;
        }
    }

    internal static class ValueCodec
    {
        internal static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        internal const char ListSeparator = '|';

        internal static bool TryCleanValue(SettingDef setting, string text, out string cleanValue, out string problem)
        {
            cleanValue = null;
            problem = null;
            if (text == null) { problem = McmText.Ui("ValueMissing", "no value"); return false; }
            switch (setting.Kind)
            {
                case SettingKind.Toggle:
                {
                    bool isOn;
                    if (TryBool(text, out isOn)) { cleanValue = isOn ? "true" : "false"; return true; }
                    problem = string.Format(McmText.Ui("ValueNotToggle", "'{0}' is not true or false"), text);
                    return false;
                }
                case SettingKind.Integer:
                {
                    long wholeNumber;
                    if (!TryLong(text, out wholeNumber)) { problem = string.Format(McmText.Ui("ValueNotWhole", "'{0}' is not a whole number"), text); return false; }
                    if (wholeNumber < setting.Min || wholeNumber > setting.Max) { problem = OutOfRange(wholeNumber, setting); return false; }
                    cleanValue = ((long)Snap(setting, wholeNumber)).ToString(Invariant);
                    return true;
                }
                case SettingKind.Slider:
                case SettingKind.Decimal:
                {
                    double decimalValue;
                    if (!TryDouble(text, out decimalValue)) { problem = string.Format(McmText.Ui("ValueNotNumber", "'{0}' is not a number"), text); return false; }
                    if (decimalValue < setting.Min - 1e-9 || decimalValue > setting.Max + 1e-9) { problem = OutOfRange(decimalValue, setting); return false; }
                    cleanValue = Math.Round(Snap(setting, decimalValue), setting.Decimals).ToString("F" + setting.Decimals, Invariant);
                    return true;
                }
                case SettingKind.Dropdown:
                    foreach (OptionDef option in setting.Options)
                    {
                        if (string.Equals(option.Value, text, StringComparison.Ordinal)) { cleanValue = option.Value; return true; }
                    }
                    problem = string.Format(McmText.Ui("ValueNotOption", "'{0}' is not one of the options"), text);
                    return false;
                case SettingKind.Text:
                    if (text.Length > setting.MaxLength) { problem = string.Format(McmText.Ui("ValueTooLong", "text is longer than {0} characters"), setting.MaxLength); return false; }
                    if (HasControlCharacter(text)) { problem = McmText.Ui("ValueControl", "text contains a control character"); return false; }
                    cleanValue = text;
                    return true;
                case SettingKind.List:
                {
                    List<string> items = SplitList(text);
                    if (items.Count > setting.MaxItems) { problem = string.Format(McmText.Ui("ListTooMany", "more than {0} entries"), setting.MaxItems); return false; }
                    foreach (string item in items)
                    {
                        if (item.Length == 0) { problem = McmText.Ui("ListEntryEmpty", "an entry is empty"); return false; }
                        if (item.Length > setting.MaxLength) { problem = string.Format(McmText.Ui("ListEntryTooLong", "an entry is longer than {0} characters"), setting.MaxLength); return false; }
                        if (HasControlCharacter(item)) { problem = McmText.Ui("ListEntryControl", "an entry contains a control character"); return false; }
                    }
                    cleanValue = JoinList(items);
                    return true;
                }
            }
            problem = McmText.Ui("ValueNone", "this row has no value");
            return false;
        }

        // Moves a number to the nearest step from Min; Max is always reachable, even when the range is not a whole number of steps.
        internal static double Snap(SettingDef setting, double value)
        {
            if (setting.Step <= 0) return Math.Max(setting.Min, Math.Min(setting.Max, value));
            double snapped = Math.Min(setting.Max, setting.Min + Math.Round((value - setting.Min) / setting.Step) * setting.Step);
            return Math.Max(setting.Min, setting.Max - value <= Math.Abs(value - snapped) ? setting.Max : snapped);
        }

        // The number of slider steps between Min and Max, with a last, shorter step to Max when needed.
        internal static int Positions(SettingDef setting)
        {
            return setting.Step <= 0 ? 0 : (int)Math.Ceiling((setting.Max - setting.Min) / setting.Step - 1e-9);
        }

        internal static bool TryBool(string text, out bool value)
        {
            string lowercaseText = text.Trim().ToLowerInvariant();
            value = lowercaseText == "true" || lowercaseText == "1" || lowercaseText == "yes" || lowercaseText == "on";
            return value || lowercaseText == "false" || lowercaseText == "0" || lowercaseText == "no" || lowercaseText == "off";
        }

        private static string OutOfRange(double value, SettingDef setting)
        {
            return string.Format(McmText.Ui("ValueOutOfRange", "{0} is outside {1} to {2}"), Format(value), Format(setting.Min), Format(setting.Max));
        }

        private static bool HasControlCharacter(string text)
        {
            for (int index = 0; index < text.Length; index++) if (char.IsControl(text[index])) return true;
            return false;
        }

        internal static List<string> SplitList(string text)
        {
            List<string> items = new List<string>();
            if (string.IsNullOrEmpty(text)) return items;
            foreach (string part in text.Split(ListSeparator)) items.Add(part.Trim());
            return items;
        }

        internal static string JoinList(List<string> items)
        {
            StringBuilder builder = new StringBuilder();
            for (int index = 0; index < items.Count; index++)
            {
                if (index > 0) builder.Append(ListSeparator);
                builder.Append(items[index]);
            }
            return builder.ToString();
        }

        internal static bool TryLong(string text, out long value)
        {
            return long.TryParse(text.Trim(), NumberStyles.Integer, Invariant, out value);
        }

        internal static bool TryDouble(string text, out double value)
        {
            if (!double.TryParse(text.Trim(), NumberStyles.Float, Invariant, out value)) return false;
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        internal static string Format(double value)
        {
            return value.ToString("0.######", Invariant);
        }

        internal static bool TryConvert<T>(string cleanValue, out T value)
        {
            value = default(T);
            if (cleanValue == null) return false;
            object result = null;
            Type targetType = typeof(T);
            if (targetType == typeof(string)) result = cleanValue;
            else if (targetType == typeof(bool)) { if (cleanValue == "true") result = true; else if (cleanValue == "false") result = false; }
            else if (targetType == typeof(int))
            {
                long wholeNumber;
                double decimalValue;
                if (TryLong(cleanValue, out wholeNumber) && wholeNumber >= int.MinValue && wholeNumber <= int.MaxValue) result = (int)wholeNumber;
                else if (TryDouble(cleanValue, out decimalValue) && Math.Abs(decimalValue) <= int.MaxValue) result = (int)Math.Round(decimalValue);
            }
            else if (targetType == typeof(long)) { long wholeNumber; if (TryLong(cleanValue, out wholeNumber)) result = wholeNumber; }
            else if (targetType == typeof(double)) { double decimalValue; if (TryDouble(cleanValue, out decimalValue)) result = decimalValue; }
            else if (targetType == typeof(float)) { double decimalValue; if (TryDouble(cleanValue, out decimalValue)) result = (float)decimalValue; }
            if (result == null) return false;
            value = (T)result;
            return true;
        }
    }

    internal static class SchemaReader
    {
        internal const int MaxSliderPositions = 10000;
        internal const int MaxPageDepth = 3;
        internal const int MaxOptions = 100;

        private static readonly string[] RootAttributes = { "SchemaVersion", "ID", "Name", "NameKey", "Description", "DescriptionKey", "Version", "Icon", "VisibleIf", "EnabledIf" };
        private static readonly string[] TabAttributes = { "ID", "Name", "NameKey", "Order", "VisibleIf", "EnabledIf" };
        private static readonly string[] CategoryAttributes = { "Name", "NameKey", "Description", "DescriptionKey", "Order", "VisibleIf", "EnabledIf" };
        private static readonly string[] RowAttributes = { "ID", "Name", "NameKey", "Description", "DescriptionKey", "Order", "ReadOnly", "VisibleIf", "EnabledIf", "Tooltip", "TooltipKey" };
        private static readonly string[] LabelAttributes = { "Text", "TextKey" };
        private static readonly string[] ButtonAttributes = { "Action", "Confirm" };
        private static readonly string[] ValueAttributes = { "Default", "Units", "UnitsKey", "Requires", "Restart", "Apply", "Scope", "FormerIDs", "Owner", "Assembly", "Type", "Member" };
        private static readonly string[] NumberAttributes = { "Min", "Max", "Step", "Decimals", "Format" };
        private static readonly string[] TextAttributes = { "MaxLength" };
        private static readonly string[] ListAttributes = { "MaxLength", "MaxItems" };
        private static readonly string[] OptionAttributes = { "Value", "Name", "NameKey" };

        // Parses and validates one declaration; any problem rejects the whole mod.
        internal static ModDef Read(string xml, string source)
        {
            return Read(xml, source, null);
        }

        // An incremental script row can refer to previously accepted settings.
        internal static ModDef Read(string xml, string source, ModDef existing)
        {
            ModDef mod = new ModDef();
            mod.Source = source;
            mod.Xml = xml;
            if (string.IsNullOrEmpty(xml)) { mod.Errors.Add("the declaration is empty"); return mod; }
            XmlDocument document = new XmlDocument();
            try
            {
                XmlReaderSettings settings = new XmlReaderSettings();
                settings.ProhibitDtd = true;
                settings.XmlResolver = null;
                settings.IgnoreComments = true;
                settings.IgnoreWhitespace = true;
                using (XmlReader reader = XmlReader.Create(new StringReader(xml.TrimStart('\uFEFF')), settings))
                {
                    document.Load(reader);
                }
            }
            catch (XmlException error)
            {
                mod.Errors.Add("malformed XML: " + error.Message);
                return mod;
            }
            XmlElement root = document.DocumentElement;
            if (root == null || root.Name != "ModConfiguration")
            {
                mod.Errors.Add("the root element must be <ModConfiguration>");
                return mod;
            }
            CheckAttributes(root, mod, "<ModConfiguration>", RootAttributes);
            string version = ReadAttribute(root, "SchemaVersion");
            if (version != null && version != "1") mod.Errors.Add("SchemaVersion must be 1 (found '" + version + "')");
            mod.Id = ReadAttribute(root, "ID");
            if (!IsModId(mod.Id)) mod.Errors.Add("mod ID '" + mod.Id + "' must be 3-96 characters of letters, digits, '.', '_' or '-' (Author.Mod is recommended)");
            mod.Name = ReadText(root, "Name") ?? mod.Id;
            mod.NameKey = ReadAttribute(root, "NameKey");
            mod.Description = ReadText(root, "Description");
            mod.DescriptionKey = ReadAttribute(root, "DescriptionKey");
            mod.Version = ReadText(root, "Version");
            mod.Icon = ReadText(root, "Icon");
            ReadConditions(root, mod, "the mod", out mod.VisibleIf, out mod.EnabledIf);

            Context context = new Context();
            context.Mod = mod;
            foreach (XmlNode node in root.ChildNodes)
            {
                XmlElement tabElement = node as XmlElement;
                if (tabElement == null) continue;
                if (tabElement.Name != "Tab") { mod.Errors.Add("unexpected <" + tabElement.Name + "> under <ModConfiguration>; only <Tab> is allowed"); continue; }
                TabDef tab = new TabDef();
                tab.Mod = mod;
                tab.Id = ReadAttribute(tabElement, "ID");
                tab.Name = ReadText(tabElement, "Name") ?? tab.Id;
                tab.NameKey = ReadAttribute(tabElement, "NameKey");
                tab.Order = ReadInteger(tabElement, "Order", 0, mod);
                CheckAttributes(tabElement, mod, "tab '" + tab.Id + "'", TabAttributes);
                ReadConditions(tabElement, mod, "tab '" + tab.Id + "'", out tab.VisibleIf, out tab.EnabledIf);
                tab.Sequence = context.Sequence++;
                if (!IsLocalId(tab.Id)) mod.Errors.Add("tab ID '" + tab.Id + "' is missing or invalid");
                else if (mod.FindTab(tab.Id) != null) mod.Errors.Add("duplicate tab ID '" + tab.Id + "'");
                mod.Tabs.Add(tab);
                ReadRows(tabElement, context, tab, tab.Items, null, 0);
            }
            if (mod.Tabs.Count == 0) mod.Errors.Add("the declaration has no <Tab>");
            CheckFormerIds(mod);
            ResolveConditions(mod, existing);
            if (!mod.Rejected) mod.SortTabs();
            return mod;
        }

        private sealed class Context
        {
            internal ModDef Mod;
            internal int Sequence;
        }

        private static void ReadRows(XmlElement parent, Context context, TabDef tab, List<SettingDef> into, SettingDef category, int depth)
        {
            ModDef mod = context.Mod;
            foreach (XmlNode child in parent.ChildNodes)
            {
                XmlElement element = child as XmlElement;
                if (element == null) continue;
                if (element.Name == "Category")
                {
                    if (category != null) { mod.Errors.Add("a <Category> cannot contain another <Category> (tab '" + tab.Id + "')"); continue; }
                    SettingDef header = new SettingDef();
                    header.Mod = mod; header.Tab = tab; header.Kind = SettingKind.Header;
                    header.Name = ReadText(element, "Name") ?? "";
                    header.NameKey = ReadAttribute(element, "NameKey");
                    header.Description = ReadText(element, "Description");
                    header.DescriptionKey = ReadAttribute(element, "DescriptionKey");
                    header.Order = ReadInteger(element, "Order", 0, mod);
                    header.Sequence = header.Block = context.Sequence++;
                    header.Inner = int.MinValue;
                    CheckAttributes(element, mod, "category '" + header.Name + "'", CategoryAttributes);
                    ReadConditions(element, mod, "category '" + header.Name + "'", out header.VisibleIf, out header.EnabledIf);
                    into.Add(header);
                    ReadRows(element, context, tab, into, header, depth);
                    continue;
                }
                SettingDef setting = ReadSetting(element, mod, tab, ref context.Sequence);
                if (setting == null) continue;
                if (category != null)
                {
                    setting.Inner = setting.Order;
                    setting.Order = category.Order;
                    setting.Block = category.Block;
                    setting.VisibleIf = Condition.And(category.VisibleIf, setting.VisibleIf);
                    setting.EnabledIf = Condition.And(category.EnabledIf, setting.EnabledIf);
                }
                into.Add(setting);
                if (setting.Kind == SettingKind.Page && setting.Id != null)
                {
                    if (depth >= MaxPageDepth) { mod.Errors.Add("submenu '" + setting.Id + "' is nested deeper than " + MaxPageDepth + " levels"); continue; }
                    ReadRows(element, context, tab, setting.Children, null, depth + 1);
                }
            }
        }

        private static SettingDef ReadSetting(XmlElement element, ModDef mod, TabDef tab, ref int sequence)
        {
            SettingDef setting = new SettingDef();
            setting.Mod = mod;
            setting.Tab = tab;
            setting.Sequence = setting.Block = sequence++;
            bool number = false;
            switch (element.Name)
            {
                case "Toggle": setting.Kind = SettingKind.Toggle; break;
                case "Slider": setting.Kind = SettingKind.Slider; break;
                case "Integer": setting.Kind = SettingKind.Integer; break;
                case "Decimal": setting.Kind = SettingKind.Decimal; break;
                case "Number": number = true; setting.Kind = SettingKind.Decimal; break;
                case "Dropdown": setting.Kind = SettingKind.Dropdown; break;
                case "Text": setting.Kind = SettingKind.Text; break;
                case "Value": setting.Kind = SettingKind.Text; break;
                case "List": setting.Kind = SettingKind.List; break;
                case "Label": case "Description": setting.Kind = SettingKind.Label; break;
                case "Separator": setting.Kind = SettingKind.Separator; break;
                case "Button": setting.Kind = SettingKind.Button; break;
                case "Page": case "Submenu": setting.Kind = SettingKind.Page; break;
                default:
                    mod.Errors.Add("unknown row <" + element.Name + "> in tab '" + tab.Id + "'");
                    return null;
            }
            setting.Id = ReadAttribute(element, "ID");
            setting.Name = ReadText(element, "Name") ?? (setting.Kind == SettingKind.Label ? ReadText(element, "Text") : null);
            setting.NameKey = ReadAttribute(element, "NameKey") ?? (setting.Kind == SettingKind.Label ? ReadAttribute(element, "TextKey") : null);
            setting.Description = ReadText(element, "Description");
            setting.DescriptionKey = ReadAttribute(element, "DescriptionKey");
            setting.Units = ReadText(element, "Units");
            setting.UnitsKey = ReadAttribute(element, "UnitsKey");
            setting.Order = ReadInteger(element, "Order", 0, mod);
            setting.ReadOnly = ReadSwitch(element, "ReadOnly", false, mod);
            string location = "row '" + (setting.Id ?? element.Name) + "' in tab '" + tab.Id + "'";
            ReadConditions(element, mod, location, out setting.VisibleIf, out setting.EnabledIf);
            if (setting.Kind != SettingKind.Page && setting.Kind != SettingKind.Dropdown)
                foreach (XmlNode childNode in element.ChildNodes)
                    if (childNode is XmlElement) { mod.Errors.Add(location + ": <" + element.Name + "> cannot contain <" + childNode.Name + ">"); break; }

            if (setting.Kind == SettingKind.Label || setting.Kind == SettingKind.Separator)
            {
                CheckAttributes(element, mod, location, RowAttributes, LabelAttributes);
                if (setting.Id != null && !IsLocalId(setting.Id)) mod.Errors.Add(location + ": invalid ID");
                if (setting.Kind == SettingKind.Label && setting.Name == null && setting.NameKey == null) mod.Errors.Add(location + ": a " + element.Name + " needs Name (or Text) or NameKey");
                return setting;
            }
            if (setting.Kind == SettingKind.Page) CheckAttributes(element, mod, location, RowAttributes);
            else if (setting.Kind == SettingKind.Button) CheckAttributes(element, mod, location, RowAttributes, ButtonAttributes);
            else if (setting.Kind == SettingKind.Text) CheckAttributes(element, mod, location, RowAttributes, ValueAttributes, TextAttributes);
            else if (setting.Kind == SettingKind.List) CheckAttributes(element, mod, location, RowAttributes, ValueAttributes, ListAttributes);
            else if (setting.Kind == SettingKind.Toggle || setting.Kind == SettingKind.Dropdown) CheckAttributes(element, mod, location, RowAttributes, ValueAttributes);
            else CheckAttributes(element, mod, location, RowAttributes, ValueAttributes, NumberAttributes);
            if (!IsLocalId(setting.Id)) { mod.Errors.Add(location + ": ID is missing or invalid"); return setting; }
            if (mod.Settings.ContainsKey(setting.Id)) { mod.Errors.Add("duplicate row ID '" + setting.Id + "'"); return setting; }
            mod.Settings[setting.Id] = setting;
            if (setting.Name == null && setting.NameKey == null) setting.Name = setting.Id;

            if (setting.Kind == SettingKind.Page) return setting;
            if (setting.Kind == SettingKind.Button)
            {
                setting.ActionId = ReadAttribute(element, "Action") ?? setting.Id;
                if (!IsLocalId(setting.ActionId)) mod.Errors.Add(location + ": Action must be a plain ID");
                setting.Confirm = ReadSwitch(element, "Confirm", false, mod);
                return setting;
            }
            if (element.Name == "Value") setting.ReadOnly = true;

            string requires = (ReadAttribute(element, "Requires") ?? (ReadSwitch(element, "Restart", false, mod) ? "restart" : "none")).ToLowerInvariant();
            if (requires == "reload") setting.Requires = SettingRequires.Reload;
            else if (requires == "restart") setting.Requires = SettingRequires.Restart;
            else if (requires != "none") mod.Errors.Add(location + ": Requires must be none, reload or restart");

            string format = ReadAttribute(element, "Format");
            if (format == "percent") setting.Percent = true;
            else if (format != null) mod.Errors.Add(location + ": Format must be percent");

            string apply = (ReadAttribute(element, "Apply") ?? "accept").ToLowerInvariant();
            if (apply == "immediate") setting.ApplyImmediately = true;
            else if (apply != "accept") mod.Errors.Add(location + ": Apply must be accept or immediate");

            string scope = (ReadAttribute(element, "Scope") ?? "global").ToLowerInvariant();
            if (scope == "global") setting.Scope = SettingScope.Global;
            else if (scope == "save") setting.Scope = SettingScope.Save;
            else if (scope == "session") setting.Scope = SettingScope.Session;
            else mod.Errors.Add(location + ": Scope must be global, save or session");
            string former = ReadAttribute(element, "FormerIDs");
            if (former != null)
            {
                foreach (string part in former.Split(','))
                {
                    string id = part.Trim();
                    if (id.Length == 0) continue;
                    if (!IsLocalId(id) || id == setting.Id) mod.Errors.Add(location + ": FormerIDs has an invalid ID '" + id + "'");
                    else if (!setting.FormerIds.Contains(id)) setting.FormerIds.Add(id);
                }
            }
            string owner = (ReadAttribute(element, "Owner") ?? "mcm").ToLowerInvariant();
            if (owner == "mcm") setting.Owner = SettingOwner.Mcm;
            else if (owner == "mod") setting.Owner = SettingOwner.Mod;
            else if (owner == "external")
            {
                setting.Owner = SettingOwner.External;
                setting.AdapterAssembly = ReadAttribute(element, "Assembly");
                setting.AdapterType = ReadAttribute(element, "Type");
                setting.AdapterMember = ReadAttribute(element, "Member");
                if (setting.AdapterAssembly == null || setting.AdapterType == null || !IsLocalId(setting.AdapterMember))
                    mod.Errors.Add(location + ": Owner=\"external\" needs Assembly, Type and Member");
                else if (ExternalAdapter.IsDenied(setting.AdapterAssembly))
                    mod.Errors.Add(location + ": Assembly cannot be a game, system or MCM assembly");
                if (setting.Kind == SettingKind.List) mod.Errors.Add(location + ": a List cannot use Owner=\"external\"");
            }
            else mod.Errors.Add(location + ": Owner must be mcm, mod or external");
            if (owner != "external" && (ReadAttribute(element, "Assembly") != null || ReadAttribute(element, "Type") != null || ReadAttribute(element, "Member") != null))
                mod.Errors.Add(location + ": Assembly, Type and Member need Owner=\"external\"");

            switch (setting.Kind)
            {
                case SettingKind.Integer:
                    ReadIntegerRange(element, setting, mod, location);
                    break;
                case SettingKind.Slider:
                case SettingKind.Decimal:
                    if (number && ReadAttribute(element, "Decimals") == null && (ReadAttribute(element, "Step") == null || DecimalsOf(ReadNumber(element, "Step", 1, mod)) == 0))
                    {
                        setting.Kind = SettingKind.Integer;
                        ReadIntegerRange(element, setting, mod, location);
                        break;
                    }
                    setting.Min = ReadNumber(element, "Min", setting.Kind == SettingKind.Slider ? 0 : -1e9, mod);
                    setting.Max = ReadNumber(element, "Max", setting.Kind == SettingKind.Slider ? 100 : 1e9, mod);
                    setting.Step = ReadNumber(element, "Step", setting.Kind == SettingKind.Slider ? 1 : 0, mod);
                    setting.Decimals = ReadInteger(element, "Decimals", DecimalsOf(setting.Step), mod);
                    if (setting.Decimals < 0 || setting.Decimals > 6) mod.Errors.Add(location + ": Decimals must be 0 to 6");
                    setting.Decimals = Math.Max(0, Math.Min(6, setting.Decimals));
                    if (setting.Step < 0) mod.Errors.Add(location + ": Step cannot be negative");
                    else if (setting.Decimals < DecimalsOf(setting.Step)) mod.Errors.Add(location + ": Decimals must allow every decimal place of Step");
                    if (setting.Kind == SettingKind.Slider)
                    {
                        if (setting.Step <= 0) mod.Errors.Add(location + ": a Slider needs Step greater than 0");
                        else if ((setting.Max - setting.Min) / setting.Step > MaxSliderPositions) mod.Errors.Add(location + ": more than " + MaxSliderPositions + " slider positions");
                    }
                    break;
                case SettingKind.Dropdown:
                    foreach (XmlNode childNode in element.ChildNodes)
                    {
                        XmlElement optionElement = childNode as XmlElement;
                        if (optionElement == null) continue;
                        if (optionElement.Name != "Option") { mod.Errors.Add(location + ": only <Option> is allowed inside <Dropdown>"); continue; }
                        CheckAttributes(optionElement, mod, location + " option", OptionAttributes);
                        OptionDef option = new OptionDef();
                        option.Value = ReadAttribute(optionElement, "Value");
                        option.Name = ReadText(optionElement, "Name") ?? option.Value;
                        option.NameKey = ReadAttribute(optionElement, "NameKey");
                        if (string.IsNullOrEmpty(option.Value)) mod.Errors.Add(location + ": every Option needs a Value");
                        else foreach (OptionDef other in setting.Options)
                            if (other.Value == option.Value) { mod.Errors.Add(location + ": duplicate Option Value '" + option.Value + "'"); break; }
                        setting.Options.Add(option);
                    }
                    if (setting.Options.Count == 0) mod.Errors.Add(location + ": a Dropdown needs at least one <Option>");
                    else if (setting.Options.Count > MaxOptions) mod.Errors.Add(location + ": a Dropdown can have at most " + MaxOptions + " options");
                    break;
                case SettingKind.Text:
                    setting.MaxLength = ReadLimitedNumber(element, "MaxLength", 128, 1024, mod, location);
                    break;
                case SettingKind.List:
                    setting.MaxLength = ReadLimitedNumber(element, "MaxLength", 64, 256, mod, location);
                    setting.MaxItems = ReadLimitedNumber(element, "MaxItems", 50, 100, mod, location);
                    break;
            }
            if (setting.Min > setting.Max) { mod.Errors.Add(location + ": Min is greater than Max"); return setting; }

            string defaultText = ReadAttribute(element, "Default");
            if (defaultText == null)
            {
                if (setting.Kind == SettingKind.Toggle) defaultText = "false";
                else if (setting.Kind == SettingKind.Dropdown && setting.Options.Count > 0) defaultText = setting.Options[0].Value;
                else if (setting.Kind == SettingKind.Text || setting.Kind == SettingKind.List) defaultText = "";
                else defaultText = ValueCodec.Format(Math.Max(setting.Min, Math.Min(setting.Max, 0)));
            }
            string cleanValue, problem;
            if (ValueCodec.TryCleanValue(setting, defaultText, out cleanValue, out problem)) setting.Default = cleanValue;
            else mod.Errors.Add(location + ": invalid Default (" + problem + ")");
            return setting;
        }

        private static void ReadIntegerRange(XmlElement element, SettingDef setting, ModDef mod, string location)
        {
            setting.Min = ReadNumber(element, "Min", int.MinValue, mod);
            setting.Max = ReadNumber(element, "Max", int.MaxValue, mod);
            setting.Step = ReadNumber(element, "Step", 1, mod);
            setting.Decimals = 0;
            if (setting.Min != Math.Floor(setting.Min) || setting.Max != Math.Floor(setting.Max)) mod.Errors.Add(location + ": Min and Max must be whole numbers");
            if (Math.Abs(setting.Min) > 1e15 || Math.Abs(setting.Max) > 1e15) mod.Errors.Add(location + ": Min and Max must be between -10^15 and 10^15");
            if (setting.Step < 1 || setting.Step != Math.Floor(setting.Step)) { mod.Errors.Add(location + ": Step must be a whole number of at least 1"); setting.Step = 1; }
        }

        private static int ReadLimitedNumber(XmlElement element, string name, int fallback, int max, ModDef mod, string location)
        {
            int value = ReadInteger(element, name, fallback, mod);
            if (value >= 1 && value <= max) return value;
            mod.Errors.Add(location + ": " + name + " must be 1 to " + max);
            return fallback;
        }

        // Rejects attributes MCM does not know, so a misspelled name is reported instead of ignored; prefixed attributes are left to other tools.
        private static void CheckAttributes(XmlElement element, ModDef mod, string location, params string[][] allowed)
        {
            foreach (XmlAttribute attribute in element.Attributes)
            {
                if (attribute.Prefix.Length > 0 || attribute.Name == "xmlns") continue;
                bool known = false;
                foreach (string[] names in allowed) known |= Array.IndexOf(names, attribute.Name) >= 0;
                if (!known) mod.Errors.Add(location + ": unknown attribute " + attribute.Name + " on <" + element.Name + ">");
            }
        }

        // Former IDs must not be current IDs, and two rows cannot claim the same one.
        private static void CheckFormerIds(ModDef mod)
        {
            Dictionary<string, string> claimed = mod.Aliases;
            foreach (SettingDef setting in mod.Settings.Values)
                foreach (string former in setting.FormerIds)
                {
                    string other;
                    if (mod.Settings.ContainsKey(former)) mod.Errors.Add("FormerIDs of '" + setting.Id + "' names '" + former + "', which is a current row ID");
                    else if (claimed.TryGetValue(former, out other)) mod.Errors.Add("FormerIDs of '" + other + "' and '" + setting.Id + "' both name '" + former + "'");
                    else claimed[former] = setting.Id;
                }
        }

        private static void ReadConditions(XmlElement element, ModDef mod, string location, out Condition visible, out Condition enabled)
        {
            visible = ReadCondition(element, "VisibleIf", mod, location);
            enabled = ReadCondition(element, "EnabledIf", mod, location);
        }

        private static Condition ReadCondition(XmlElement element, string name, ModDef mod, string location)
        {
            string text = ReadAttribute(element, name);
            if (text == null) return null;
            string problem;
            Condition condition = Condition.Parse(text, out problem);
            if (condition == null) mod.Errors.Add(location + ": " + name + " " + problem);
            return condition;
        }

        private static void ResolveConditions(ModDef mod, ModDef existing)
        {
            CheckReferences(mod, existing, mod.VisibleIf, null, "the mod");
            CheckReferences(mod, existing, mod.EnabledIf, null, "the mod");
            foreach (TabDef tab in mod.Tabs)
            {
                CheckReferences(mod, existing, tab.VisibleIf, null, tab.Id);
                CheckReferences(mod, existing, tab.EnabledIf, null, tab.Id);
            }
            foreach (SettingDef setting in mod.AllRows())
            {
                CheckReferences(mod, existing, setting.VisibleIf, setting, setting.Id ?? setting.Name);
                CheckReferences(mod, existing, setting.EnabledIf, setting, setting.Id ?? setting.Name);
            }
        }

        private static void CheckReferences(ModDef mod, ModDef existing, Condition condition, SettingDef owner, string name)
        {
            if (condition == null) return;
            foreach (string id in condition.References)
            {
                SettingDef target;
                string location = "condition '" + condition.Text + "' on '" + name + "'";
                if (!mod.Settings.TryGetValue(id, out target) && existing != null) existing.Settings.TryGetValue(id, out target);
                if (target == null || !target.HasValue) mod.Errors.Add(location + ": '" + id + "' is not a setting of this mod");
                else if (target.Kind == SettingKind.List) mod.Errors.Add(location + ": '" + id + "' is a List setting and cannot drive conditions");
                else if (target == owner) mod.Errors.Add(location + ": a row cannot depend on itself");
            }
        }

        private static string ReadAttribute(XmlElement element, string name)
        {
            XmlAttribute attribute = element.Attributes[name];
            return attribute == null ? null : attribute.Value;
        }

        private static string ReadText(XmlElement element, string name)
        {
            string value = ReadAttribute(element, name);
            return value == null ? null : value.Trim();
        }

        private static int ReadInteger(XmlElement element, string name, int fallback, ModDef mod)
        {
            string text = ReadAttribute(element, name);
            if (text == null) return fallback;
            long value;
            if (!ValueCodec.TryLong(text, out value) || value < int.MinValue || value > int.MaxValue)
            {
                mod.Errors.Add(name + " on <" + element.Name + "> must be a whole number");
                return fallback;
            }
            return (int)value;
        }

        private static double ReadNumber(XmlElement element, string name, double fallback, ModDef mod)
        {
            string text = ReadAttribute(element, name);
            if (text == null) return fallback;
            double value;
            if (!ValueCodec.TryDouble(text, out value) || Math.Abs(value) > 1e15)
            {
                mod.Errors.Add(name + " on <" + element.Name + "> must be a number between -10^15 and 10^15");
                return fallback;
            }
            return value;
        }

        private static bool ReadSwitch(XmlElement element, string name, bool fallback, ModDef mod)
        {
            string text = ReadAttribute(element, name);
            if (text == null) return fallback;
            bool value;
            if (ValueCodec.TryBool(text, out value)) return value;
            mod.Errors.Add(name + " on <" + element.Name + "> must be true or false");
            return fallback;
        }

        private static int DecimalsOf(double step)
        {
            string text = ValueCodec.Format(step);
            int dot = text.IndexOf('.');
            return dot < 0 ? 0 : Math.Min(6, text.Length - dot - 1);
        }

        internal static bool IsModId(string id)
        {
            if (id == null || id.Length < 3 || id.Length > 96 || id.StartsWith(".") || id.EndsWith(".")) return false;
            return HasValidIdCharacters(id);
        }

        internal static bool IsLocalId(string id)
        {
            return id != null && id.Length >= 1 && id.Length <= 64 && HasValidIdCharacters(id);
        }

        private static bool HasValidIdCharacters(string id)
        {
            foreach (char character in id)
            {
                bool letter = (character >= 'a' && character <= 'z') || (character >= 'A' && character <= 'Z') || (character >= '0' && character <= '9');
                if (!letter && character != '.' && character != '_' && character != '-') return false;
            }
            return true;
        }
    }

    internal enum StoreResult { Saved, Full, Locked, Failed }

    // Keeps values: global ones in the game's options file with a recovery copy in each save, save ones in the save, session ones in memory.
    internal static class SettingsStore
    {
        private const string Format = "MCM2";
        private const string FormatV1 = "MCM1";
        private const string CacheTag = "ModConfigurationMenu.Global.MCM2";
        private const string StoreName = "McmSettings";
        private const string SnapshotName = "McmSnapshot";
        internal const int MaxBytes = 1 << 18;

        private enum Record { Absent, Valid, Unreadable, Failed }

        [PersistableStatic] private static string sSaveData;

        private static readonly Dictionary<string, string> sGlobal = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> sSave = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> sSession = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> sPending = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> sHeld = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, bool> sDelivered = new Dictionary<string, bool>(StringComparer.Ordinal);
        private static readonly Dictionary<string, int[]> sWords = new Dictionary<string, int[]>(StringComparer.Ordinal);
        private static bool sLoaded, sLocked, sHasOptionsRecord, sWorldLoaded;
        private static string sMirror, sWorldId, sReceipt;
        private static string sProfiles = "";
        // Cache only the committed catalog. The dialog edits a separate copy.
        private static string sLastProfileText;
        private static ProfileBook sSavedProfiles;
        internal static string ProfileValue(SettingDef setting)
        {
            if (setting.Scope != SettingScope.Save) return null;
            string data = ProfileData;
            if (string.IsNullOrEmpty(data)) return null;
            if (!object.ReferenceEquals(data, sLastProfileText))
            {
                sSavedProfiles = ProfileBook.Open();
                sLastProfileText = data;
            }
            return Valid(setting, sSavedProfiles.Value(setting));
        }

        internal static string ProfileData
        {
            get { LoadGlobals(); return sLoaded && !sLocked ? sProfiles : null; }
        }
        private static bool sKnownWorld;

        private static string NewId()
        {
            return DateTime.UtcNow.Ticks.ToString("x", CultureInfo.InvariantCulture) + new Random().Next().ToString("x", CultureInfo.InvariantCulture);
        }
        private static int sGeneration;

        internal static bool WorldLoaded { get { return sWorldLoaded; } }

        internal static int Generation { get { return sGeneration; } }

        internal static bool Locked { get { LoadGlobals(); return sLocked; } }

        internal static string MakeKey(string modId, string settingId)
        {
            return modId + "\u001f" + settingId;
        }

        private static Dictionary<string, string> Table(SettingScope scope)
        {
            LoadGlobals();
            return scope == SettingScope.Save ? sSave : scope == SettingScope.Session ? sSession : sGlobal;
        }

        // Finds a setting's entry in a table under its ID or one of its former IDs.
        private static string Find(Dictionary<string, string> table, SettingDef setting, out string key)
        {
            string value;
            key = setting.Key;
            if (table.TryGetValue(key, out value)) return value;
            foreach (string former in setting.FormerIds)
            {
                key = MakeKey(setting.Mod.Id, former);
                if (table.TryGetValue(key, out value)) return value;
            }
            key = null;
            return null;
        }

        private static string Valid(SettingDef setting, string stored)
        {
            string cleanValue, problem;
            return stored != null && ValueCodec.TryCleanValue(setting, stored, out cleanValue, out problem) ? cleanValue : null;
        }

        private static void ReplaceValue(Dictionary<string, string> table, SettingDef setting, string value)
        {
            foreach (string former in setting.FormerIds) table.Remove(MakeKey(setting.Mod.Id, former));
            if (value == null) table.Remove(setting.Key); else table[setting.Key] = value;
        }

        internal static string Read(SettingDef setting)
        {
            return SavedValue(setting) ?? setting.Default;
        }

        // Returns the valid value MCM keeps for a setting, or null when it keeps none.
        internal static string SavedValue(SettingDef setting)
        {
            string key;
            return Valid(setting, Find(Table(setting.Scope), setting, out key));
        }

        // Returns a save setting's change confirmed at the main menu and not yet kept by a saved game.
        internal static string Pending(SettingDef setting)
        {
            LoadGlobals();
            string key;
            return Valid(setting, Find(sPending, setting, out key));
        }

        // True when a main menu change could not reach the game it was loaded into, so it waits for that game.
        internal static bool IsHeld(SettingDef setting)
        {
            string key;
            return Find(sPending, setting, out key) != null && sHeld.ContainsKey(key);
        }

        // Returns the main menu change the loaded world should receive now, or null.
        internal static string Deliverable(SettingDef setting)
        {
            LoadGlobals();
            string key, holder;
            string value = Valid(setting, Find(sPending, setting, out key));
            if (value == null || !sWorldLoaded || sDelivered.ContainsKey(key)) return null;
            return !sHeld.TryGetValue(key, out holder) || holder == sWorldId ? value : null;
        }

        internal static void MarkDelivered(SettingDef setting)
        {
            string key;
            if (Find(sPending, setting, out key) == null || sDelivered.ContainsKey(key)) return;
            // Persist a hold before saving is attempted. A crash cannot acknowledge delivery.
            if (sReceipt == null) sReceipt = "!" + NewId();
            sDelivered[key] = sHeld.ContainsKey(key);
            sHeld[key] = sReceipt;
        }

        internal static void WritePending(SettingDef setting, string cleanValue)
        {
            LoadGlobals();
            ClearPending(setting);
            sPending[setting.Key] = cleanValue;
        }

        internal static void ClearPending(SettingDef setting)
        {
            LoadGlobals();
            foreach (string former in setting.FormerIds)
            {
                string key = MakeKey(setting.Mod.Id, former);
                sPending.Remove(key);
                sHeld.Remove(key);
                sDelivered.Remove(key);
            }
            sPending.Remove(setting.Key);
            sHeld.Remove(setting.Key);
            sDelivered.Remove(setting.Key);
        }

        // Keep only the affected entries, including keys from older mod versions.
        internal static McmAction RememberValues(List<SettingDef> changes)
        {
            string oldSave = sSaveData;
            List<McmAction> undo = new List<McmAction>();
            foreach (SettingDef setting in changes)
            {
                RememberKey(undo, setting.Scope, setting.Key);
                foreach (string oldId in setting.FormerIds)
                    RememberKey(undo, setting.Scope, MakeKey(setting.Mod.Id, oldId));
            }
            return delegate
            {
                foreach (McmAction restore in undo) restore();
                sSaveData = oldSave;
            };
        }

        private static void RememberKey(List<McmAction> undo, SettingScope scope, string key)
        {
            RememberEntry(undo, Table(scope), key);
            if (scope != SettingScope.Save) return;
            RememberEntry(undo, sPending, key);
            if (sHeld.Count > 0) RememberEntry(undo, sHeld, key);
            if (sDelivered.Count > 0) RememberEntry(undo, sDelivered, key);
        }

        private static void RememberEntry<T>(List<McmAction> undo, Dictionary<string, T> table, string key)
        {
            T value;
            bool existed = table.TryGetValue(key, out value);
            undo.Add(delegate { if (existed) table[key] = value; else table.Remove(key); });
        }

        internal static void Write(SettingDef setting, string cleanValue)
        {
            ReplaceValue(Table(setting.Scope), setting, cleanValue);
        }

        // An edit accepted in a world replaces the main menu change waiting for that world.
        internal static void RemoveReplacedChange(SettingDef setting)
        {
            string key, holder;
            if (Find(sPending, setting, out key) != null && (!sHeld.TryGetValue(key, out holder) || holder == sWorldId || holder == sReceipt)) ClearPending(setting);
        }

        // Updates the save copy MCM already keeps for a setting another mod owns, so the save holds that mod's live value.
        internal static void Refresh(SettingDef setting, string cleanValue)
        {
            string key;
            if (Find(sSave, setting, out key) != null) ReplaceValue(sSave, setting, cleanValue);
        }

        internal static string ReadState(string modId, string name)
        {
            string value;
            return Table(SettingScope.Global).TryGetValue(MakeKey(modId, "~" + name), out value) ? value : null;
        }

        // Keeps interface state in memory; it reaches the options file with the next write, at the latest when Mod Options closes.
        internal static void WriteState(string modId, string name, string value)
        {
            string key = MakeKey(modId, "~" + name);
            if (value == null) Table(SettingScope.Global).Remove(key); else Table(SettingScope.Global)[key] = value;
        }

        // True when the options file copy still fits after the given global and main menu writes; a null value removes an entry.
        internal static bool FitsInStorage(List<KeyValuePair<SettingDef, string>> globals, List<KeyValuePair<SettingDef, string>> pending, string profiles)
        {
            LoadGlobals();
            Dictionary<string, string> global = new Dictionary<string, string>(sGlobal, StringComparer.Ordinal);
            Dictionary<string, string> queued = new Dictionary<string, string>(sPending, StringComparer.Ordinal);
            foreach (KeyValuePair<SettingDef, string> pair in globals) ReplaceValue(global, pair.Key, pair.Value);
            foreach (KeyValuePair<SettingDef, string> pair in pending) ReplaceValue(queued, pair.Key, pair.Value);
            // Reserve the fourth field for each pending row, even before its first delivery.
            int bytes = Encoding.UTF8.GetByteCount(OptionsText(global, queued, profiles ?? sProfiles));
            foreach (string key in queued.Keys)
            {
                string holder;
                int used = sHeld.TryGetValue(key, out holder) ? 1 + Escape(holder).Length : 0;
                bytes += Math.Max(0, 26 - used);
                if (bytes > MaxBytes) return false;
            }
            return bytes <= MaxBytes;
        }

        internal static void OnWorldLoadStarted()
        {
            sWorldLoaded = false;
        }

        // Reads the loaded save's copy; its global values only fill in for an options file that is missing or unreadable.
        internal static void OnWorldLoadFinished()
        {
            LoadGlobals();
            sSave.Clear();
            sDelivered.Clear();
            Dictionary<string, string> saved = new Dictionary<string, string>(StringComparer.Ordinal);
            sReceipt = null;
            sWorldId = Parse(sSaveData, sSave, saved, null, null);
            sKnownWorld = !string.IsNullOrEmpty(sWorldId);
            // A receipt is evidence only when read from the loaded world. A save callback alone proves nothing.
            if (sReceipt != null)
            {
                foreach (string key in new List<string>(sHeld.Keys))
                    if (sHeld[key] == sReceipt) { sPending.Remove(key); sHeld.Remove(key); }
                sReceipt = null;
            }
            if (!sHasOptionsRecord)
                foreach (KeyValuePair<string, string> pair in saved)
                    if (!sGlobal.ContainsKey(pair.Key)) sGlobal[pair.Key] = pair.Value;
            if (!sKnownWorld) sWorldId = NewId();
            sWorldLoaded = true;
            sGeneration++;
            Persist();
        }

        // Keep the queued values until a matching save loads. Repeated attempts in one world share a receipt.
        internal static void OnWorldSaving()
        {
            if (!sWorldLoaded) return;
            // Do not undo these holds on quit once a save has been attempted.
            sDelivered.Clear();
            sSaveData = SaveText();
        }

        // Main menu changes the world never received wait for that world; ones it received but never saved stay queued.
        internal static void OnWorldQuit()
        {
            LoadGlobals();
            foreach (KeyValuePair<string, bool> delivery in sDelivered)
            {
                if (delivery.Value) sHeld[delivery.Key] = sWorldId;
                else sHeld.Remove(delivery.Key);
            }
            if (sWorldId != null)
                foreach (string key in sPending.Keys)
                    if (!sDelivered.ContainsKey(key) && !sHeld.ContainsKey(key)) sHeld[key] = sKnownWorld ? sWorldId : "?";
            sReceipt = null;
            sKnownWorld = false;
            sDelivered.Clear();
            sWorldLoaded = false;
            sWorldId = null;
            sSave.Clear();
            sSaveData = null;
            sGeneration++;
            Persist();
        }

        // Loads the copy kept in the game's options file once a read succeeds; an unreadable copy is never overwritten without consent.
        private static void LoadGlobals()
        {
            if (sLoaded) return;
            string text = null;
            Record record = Record.Failed;
            if (!Safe.Run(delegate { record = LoadText(StoreName, out text); }) || record == Record.Failed) return;
            sLoaded = true;
            sLocked = record == Record.Unreadable;
            sHasOptionsRecord = record == Record.Valid;
            sMirror = sHasOptionsRecord ? text : null;
            if (record == Record.Absent && CacheManager.IsCachingEnabled)
            {
                byte[] data = null;
                Safe.Run(delegate { data = CacheManager.LoadRawTuningData(CacheTag); });
                if (data != null) text = Encoding.UTF8.GetString(data, 0, data.Length);
            }
            Dictionary<string, string> global = new Dictionary<string, string>(StringComparer.Ordinal);
            Dictionary<string, string> pending = new Dictionary<string, string>(StringComparer.Ordinal);
            Dictionary<string, string> heldChanges = new Dictionary<string, string>(StringComparer.Ordinal);
            // The trailing profile block belongs only to options. Preserve it on navigation and world saves.
            int offset = text == null ? -1 : text.IndexOf("\nB\t", StringComparison.Ordinal);
            sProfiles = offset < 0 ? "" : text.Substring(offset + 1);
            Parse(offset < 0 ? text : text.Substring(0, offset), null, global, pending, heldChanges);
            foreach (KeyValuePair<string, string> pair in global) if (!sGlobal.ContainsKey(pair.Key)) sGlobal[pair.Key] = pair.Value;
            // rc27 wrote the same edit to the active profile and the one-shot queue.
            ProfileBook previous = pending.Count > 0 && sProfiles.Length > 0 ? ProfileBook.Open() : null;
            foreach (KeyValuePair<string, string> pair in pending)
            {
                if (previous != null && previous.Duplicates(pair)) continue;
                if (sPending.ContainsKey(pair.Key)) continue;
                sPending[pair.Key] = pair.Value;
                string holder;
                if (heldChanges.TryGetValue(pair.Key, out holder)) sHeld[pair.Key] = holder;
            }
        }

        // Allows the next write to replace an options file copy that could not be read.
        internal static void Unlock()
        {
            LoadGlobals();
            sLocked = false;
        }

        // Updates the save copy and, when anything changed, the options file copy; the options copy is left alone if it cannot be written.
        internal static StoreResult Persist() { return Persist(null); }

        internal static StoreResult Persist(string profiles)
        {
            LoadGlobals();
            if (sWorldLoaded) sSaveData = SaveText();
            if (!sLoaded) return StoreResult.Failed;
            string text = OptionsText(sGlobal, sPending, profiles ?? sProfiles);
            if (text == sMirror || (sMirror == null && profiles == null && sGlobal.Count == 0 && sPending.Count == 0 && sProfiles.Length == 0)) return StoreResult.Saved;
            if (sLocked) return StoreResult.Locked;
            StoreResult result = SaveText(StoreName, text);
            if (result != StoreResult.Saved) return result;
            if (profiles != null) sProfiles = profiles;
            sMirror = text;
            sHasOptionsRecord = true;
            return result;
        }

        private static string SaveText()
        {
            StringBuilder text = new StringBuilder(Format).Append('\n');
            Append(text, 'G', sGlobal, null);
            Append(text, 'S', sSave, null);
            if (sReceipt != null) text.Append("R\t").Append(sReceipt).Append('\n');
            if (sWorldId != null) text.Append("W\t").Append(Escape(sWorldId)).Append('\n');
            return text.ToString();
        }

        private static string OptionsText(Dictionary<string, string> global, Dictionary<string, string> pending, string profiles)
        {
            StringBuilder text = new StringBuilder(Format).Append('\n');
            Append(text, 'G', global, null);
            Append(text, 'P', pending, sHeld);
            text.Append(profiles);
            return text.ToString();
        }

        // Returns the saved snapshot, an empty one when none exists, or null when it exists but cannot be read.
        internal static Dictionary<string, string> LoadSnapshot(out bool found)
        {
            string text = null;
            Record record = Record.Failed;
            Safe.Run(delegate { record = LoadText(SnapshotName, out text); });
            found = record != Record.Absent;
            if (record != Record.Valid && record != Record.Absent) return null;
            Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.Ordinal);
            Parse(text, values, null, null, null);
            return values;
        }

        // Finds a setting's entry in a snapshot under its ID or a former ID.
        internal static string ReadSavedSetting(Dictionary<string, string> values, SettingDef setting)
        {
            string key;
            return Find(values, setting, out key);
        }

        internal static void WriteSavedSetting(Dictionary<string, string> values, SettingDef setting, string value)
        {
            ReplaceValue(values, setting, value);
        }

        // Reads text that SaveText split into integer properties of the game's options file.
        private static Record LoadText(string name, out string text)
        {
            text = null;
            int length = DeviceConfig.GetProperty(name + "Length", -1);
            if (length == -1 || length == 0) return Record.Absent;
            if (length < 0 || length > MaxBytes) return Record.Unreadable;
            int[] words = new int[(length + 3) / 4];
            byte[] data = new byte[length];
            for (int index = 0; index < words.Length; index++)
            {
                words[index] = DeviceConfig.GetProperty(name + index.ToString(CultureInfo.InvariantCulture), 0);
                for (int byteIndex = 0; byteIndex < 4 && 4 * index + byteIndex < length; byteIndex++) data[4 * index + byteIndex] = (byte)(words[index] >> (8 * byteIndex));
            }
            uint hash = Hash(data);
            int check = DeviceConfig.GetProperty(name + "Check", 0);
            if (check != (int)(hash & 0x7FFFFFFFu) && check != (int)hash) return Record.Unreadable;
            text = Encoding.UTF8.GetString(data, 0, length);
            int end = text.IndexOf('\n');
            string header = end < 0 ? text : text.Substring(0, end);
            if (header != Format && header != FormatV1) { text = null; return Record.Unreadable; }
            sWords[name] = words;
            return Record.Valid;
        }

        // Stores text in the game's options file as numbered non-negative integer properties, writing only the words that changed.
        private static StoreResult SaveText(string name, string text)
        {
            byte[] data = Encoding.UTF8.GetBytes(text);
            if (data.Length > MaxBytes) return StoreResult.Full;
            int[] words = new int[(data.Length + 3) / 4];
            for (int index = 0; index < data.Length; index++) words[index / 4] |= data[index] << (8 * (index % 4));
            int check = (int)(Hash(data) & 0x7FFFFFFFu);
            int[] old;
            sWords.TryGetValue(name, out old);
            bool verified = false, started = false;
            int priorLength = 0, priorCheck = 0;
            bool done = Safe.Run(delegate
            {
                priorLength = DeviceConfig.GetProperty(name + "Length", 0);
                priorCheck = DeviceConfig.GetProperty(name + "Check", 0);
                int stale = old != null ? old.Length
                    : (Math.Min(MaxBytes, Math.Max(0, priorLength)) + 3) / 4;
                started = true;
                for (int index = 0; index < words.Length; index++)
                    if (old == null || index >= old.Length || old[index] != words[index]) DeviceConfig.SetProperty(name + index.ToString(CultureInfo.InvariantCulture), words[index]);
                for (int index = words.Length; index < stale; index++) DeviceConfig.SetProperty(name + index.ToString(CultureInfo.InvariantCulture), 0);
                DeviceConfig.SetProperty(name + "Length", data.Length);
                DeviceConfig.SetProperty(name + "Check", check);
                DeviceConfig.SaveOptions();
                if (DeviceConfig.GetProperty(name + "Length", -1) != data.Length || DeviceConfig.GetProperty(name + "Check", -1) != check) return;
                for (int index = 0; index < words.Length; index++)
                    if (DeviceConfig.GetProperty(name + index.ToString(CultureInfo.InvariantCulture), -1) != words[index]) return;
                verified = true;
            });
            if (!done || !verified)
            {
                // Best effort only. Restore the last verified payload if a partial write damaged it.
                if (started && old != null && priorLength > 0 && priorLength <= MaxBytes && (priorLength + 3) / 4 == old.Length)
                    Safe.Run(delegate
                    {
                        for (int index = 0; index < old.Length; index++) DeviceConfig.SetProperty(name + index.ToString(CultureInfo.InvariantCulture), old[index]);
                        DeviceConfig.SetProperty(name + "Length", priorLength);
                        DeviceConfig.SetProperty(name + "Check", priorCheck);
                        DeviceConfig.SaveOptions();
                    });
                sWords.Remove(name);
                if (name == StoreName) sMirror = "";
                return StoreResult.Failed;
            }
            sWords[name] = words;
            return StoreResult.Saved;
        }

        private static uint Hash(byte[] data)
        {
            uint hash = 2166136261;
            foreach (byte nextByte in data) hash = (hash ^ nextByte) * 16777619;
            return hash;
        }

        internal static void Append(StringBuilder text, char scope, Dictionary<string, string> table, Dictionary<string, string> holders)
        {
            List<string> keys = new List<string>(table.Keys);
            keys.Sort(StringComparer.Ordinal);
            foreach (string key in keys)
            {
                text.Append(scope).Append('\t').Append(Escape(key)).Append('\t').Append(Escape(table[key]));
                string holder;
                if (holders != null && holders.TryGetValue(key, out holder)) text.Append('\t').Append(Escape(holder));
                text.Append('\n');
            }
        }

        // Reads MCM1 or MCM2 text into the given tables and returns the world ID it names, if any.
        private static string Parse(string data, Dictionary<string, string> save, Dictionary<string, string> global, Dictionary<string, string> pending, Dictionary<string, string> heldChanges)
        {
            if (string.IsNullOrEmpty(data)) return null;
            string[] lines = data.Split('\n');
            if (lines[0] != Format && lines[0] != FormatV1) return null;
            string world = null;
            for (int index = 1; index < lines.Length; index++)
            {
                string[] parts = lines[index].Split('\t');
                if (save == sSave && parts.Length == 2 && parts[0] == "R" && parts[1].StartsWith("!", StringComparison.Ordinal)) { sReceipt = parts[1]; continue; }
                if (parts.Length == 2 && parts[0] == "W") { world = Unescape(parts[1]); continue; }
                if (parts.Length < 3 || parts.Length > 4) continue;
                string key = Unescape(parts[1]), value = Unescape(parts[2]);
                if (key == null || value == null || key.IndexOf('\u001f') <= 0) continue;
                if (parts[0] == "G" && global != null) global[key] = value;
                else if (parts[0] == "S" && save != null) save[key] = value;
                else if (parts[0] == "P" && pending != null)
                {
                    pending[key] = value;
                    string holder = parts.Length == 4 ? Unescape(parts[3]) : null;
                    if (!string.IsNullOrEmpty(holder) && heldChanges != null) heldChanges[key] = holder;
                }
            }
            return world;
        }

        // Escapes separators and every character outside printable ASCII but the key separator, so each stored word stays a positive number.
        internal static string Escape(string text)
        {
            StringBuilder builder = new StringBuilder(text.Length);
            foreach (char character in text)
            {
                if (character == '\\') builder.Append("\\\\");
                else if (character == '\t') builder.Append("\\t");
                else if (character == '\n') builder.Append("\\n");
                else if (character == '\r') builder.Append("\\r");
                else if ((character < ' ' && character != '\u001f') || character > '~') builder.Append("\\u").Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
                else builder.Append(character);
            }
            return builder.ToString();
        }

        internal static string Unescape(string text)
        {
            StringBuilder builder = new StringBuilder(text.Length);
            for (int index = 0; index < text.Length; index++)
            {
                char character = text[index];
                if (character != '\\') { builder.Append(character); continue; }
                if (++index >= text.Length) return null;
                switch (text[index])
                {
                    case '\\': builder.Append('\\'); break;
                    case 't': builder.Append('\t'); break;
                    case 'n': builder.Append('\n'); break;
                    case 'r': builder.Append('\r'); break;
                    case 'u':
                        int code;
                        if (index + 4 >= text.Length) return null;
                        if (!int.TryParse(text.Substring(index + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code)) return null;
                        builder.Append((char)code);
                        index += 4;
                        break;
                    default: return null;
                }
            }
            return builder.ToString();
        }
    }

    // One private working copy per dialog. No profile changes reach the store until Accept.
    internal sealed class ProfileBook
    {
        private sealed class Profile
        {
            internal string Name;
            internal Dictionary<string, string> Values = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        private readonly List<Profile> mItems = new List<Profile>();
        internal int Active { get; private set; }
        internal bool Dirty { get; private set; }
        internal bool Unavailable { get; private set; }
        internal int Count { get { return mItems.Count; } }
        internal string Name(int profileIndex) { return mItems[profileIndex].Name; }
        private Profile Current { get { return mItems[Active]; } }
        internal const int NameLength = 32;

        private ProfileBook()
        {
            mItems.Add(new Profile { Name = "Default" });
        }

        internal static ProfileBook Open()
        {
            ProfileBook book = new ProfileBook();
            string data = SettingsStore.ProfileData;
            if (data == null) { book.Unavailable = true; return book; }
            if (data.Length != 0)
            {
                if (book.ReadProfileText(data)) return book;
                return new ProfileBook { Unavailable = true };
            }
            // Keep the old snapshot in place. Import a copy once, on the next accepted change.
            bool found;
            Dictionary<string, string> old = SettingsStore.LoadSnapshot(out found);
            if (found && old != null)
            {
                book.mItems.Add(new Profile { Name = "Saved Settings", Values = old });
                // Avoid silently writing a large imported snapshot on an unrelated Accept.
                // A profile action commits the migration alongside its settings.
            }
            return book;
        }

        internal string NameError(string name, bool rename)
        {
            if (string.IsNullOrEmpty(name) || name.Trim() != name || name.Length > NameLength || name.IndexOfAny(new char[] { '<', '>', '\r', '\n', '\t' }) >= 0)
                return McmText.Ui("InvalidProfile", "Enter a valid profile name.");
            for (int index = 0; index < Count; index++)
                if ((!rename || index != Active) && Name(index).Length == name.Length && McmText.ContainsIgnoringCase(Name(index), name))
                    return McmText.Ui("DuplicateProfile", "A profile with this name already exists.");
            return null;
        }

        private bool ReadProfileText(string data)
        {
            string[] lines = data.Split('\n');
            int selected;
            if (!lines[0].StartsWith("B\t1\t", StringComparison.Ordinal) ||
                !int.TryParse(lines[0].Substring(4), NumberStyles.None, CultureInfo.InvariantCulture, out selected)) return false;
            Profile item = null;
            for (int index = 1; index < lines.Length; index++)
            {
                if (index == lines.Length - 1 && lines[index].Length == 0) break;
                string[] parts = lines[index].Split('\t');
                if (parts.Length == 2 && parts[0] == "N")
                {
                    string name = SettingsStore.Unescape(parts[1]);
                    if (item == null)
                    {
                        if (name != "Default") return false;
                        item = mItems[0];
                    }
                    else
                    {
                        if (NameError(name, false) != null) return false;
                        item = new Profile { Name = name };
                        mItems.Add(item);
                    }
                }
                else if (item != null && parts.Length == 3 && parts[0] == "V")
                {
                    string key = SettingsStore.Unescape(parts[1]), value = SettingsStore.Unescape(parts[2]);
                    if (key == null || key.IndexOf('\u001f') <= 0 || value == null || item.Values.ContainsKey(key)) return false;
                    item.Values.Add(key, value);
                }
                else return false;
            }
            if (item == null || selected < 0 || selected >= Count) return false;
            Active = selected;
            return true;
        }

        internal string BuildProfileText(Dictionary<string, string> updated)
        {
            StringBuilder data = new StringBuilder("B\t1\t").Append(Active.ToString(CultureInfo.InvariantCulture)).Append('\n');
            foreach (Profile item in mItems)
            {
                data.Append("N\t").Append(SettingsStore.Escape(item.Name)).Append('\n');
                SettingsStore.Append(data, 'V', item == Current && updated != null ? updated : item.Values, null);
            }
            return data.ToString();
        }

        private static bool CanInclude(SettingDef setting)
        {
            return setting.HasValue && !setting.ReadOnly && setting.Scope != SettingScope.Session;
        }

        // Capture a real value only. A missing binding or unloaded world never supplies a fabricated default.
        private static void Capture(Profile item, Transaction edits, bool globalsOnly)
        {
            foreach (ModDef mod in Registry.Accepted())
                foreach (SettingDef setting in mod.Settings.Values)
                {
                    if (!CanInclude(setting) || (globalsOnly && setting.Scope != SettingScope.Global)) continue;
                    string value;
                    if (globalsOnly && SettingsStore.ReadSavedSetting(item.Values, setting) != null) continue;
                    if (edits != null && edits.IsStaged(setting))
                        value = edits.IsCleared(setting) ? null : edits.Current(setting);
                    else if (setting.Scope == SettingScope.Save && !SettingsStore.WorldLoaded)
                        value = SettingsStore.IsHeld(setting) ? null : SettingsStore.Pending(setting);
                    else if (!Registry.TryReadValue(setting, out value)) continue;
                    if (value != null) SettingsStore.WriteSavedSetting(item.Values, setting, value);
                }
        }

        private bool mOriginalSaved;
        private void PreserveOriginal()
        {
            if (mOriginalSaved) return;
            Capture(Current, null, true);
            mOriginalSaved = true;
        }

        internal bool Create(string name, Transaction edits)
        {
            if (Unavailable || NameError(name, false) != null) return false;
            PreserveOriginal();
            Profile copy = new Profile { Name = name, Values = new Dictionary<string, string>(Current.Values, StringComparer.Ordinal) };
            Capture(copy, edits, false);
            mItems.Add(copy);
            Active = Count - 1;
            Dirty = true;
            return true;
        }

        internal bool Rename(string name)
        {
            if (Unavailable || Active == 0 || NameError(name, true) != null) return false;
            Current.Name = name;
            Dirty = true;
            return true;
        }

        internal bool Delete()
        {
            if (Unavailable || Active == 0) return false;
            mItems.RemoveAt(Active);
            Active = 0;
            mOriginalSaved = true;
            Dirty = true;
            return true;
        }

        internal void Select(int index)
        {
            if (Unavailable || index < 0 || index >= Count || Active == index) return;
            PreserveOriginal();
            Active = index;
            Dirty = true;
        }

        internal bool Duplicates(KeyValuePair<string, string> queued)
        {
            string value;
            return !Unavailable && Current.Values.TryGetValue(queued.Key, out value) && value == queued.Value;
        }

        internal string Value(SettingDef setting)
        {
            return !Unavailable && CanInclude(setting) ? SettingsStore.ReadSavedSetting(Current.Values, setting) : null;
        }

        internal int Preview(Transaction edits)
        {
            int skipped = 0;
            foreach (ModDef mod in Registry.Accepted())
                foreach (SettingDef setting in mod.Settings.Values)
                {
                    string value = Value(setting), problem;
                    if (value == null)
                    {
                        if (CanInclude(setting) && setting.Scope == SettingScope.Save && !SettingsStore.WorldLoaded)
                            edits.ShowMenuDefault(setting);
                        continue;
                    }
                    if (!Registry.CanStore(setting) || !edits.Readable(setting) || !edits.EditValue(setting, value, out problem)) { skipped++; continue; }
                }
            return skipped;
        }

        internal string PrepareProfile(Transaction edits, List<SettingDef> changes, out Dictionary<string, string> updated)
        {
            updated = null;
            if (Unavailable) return null;
            foreach (SettingDef setting in changes)
            {
                if (!CanInclude(setting) || edits.IsCleared(setting)) continue;
                if (setting.Scope == SettingScope.Global && Count == 1 && Value(setting) == null) continue;
                if (updated == null) updated = new Dictionary<string, string>(Current.Values, StringComparer.Ordinal);
                SettingsStore.WriteSavedSetting(updated, setting, edits.Current(setting));
            }
            return Dirty || updated != null ? BuildProfileText(updated) : null;
        }

        internal void ConfirmProfile(Dictionary<string, string> updated)
        {
            if (updated != null) Current.Values = updated;
            Dirty = false;
            mOriginalSaved = false;
        }
    }

    // The outcome of applying edits: what failed and why, how many took effect, and whether the options file was written.
    internal sealed class CommitResult
    {
        internal readonly List<string> Failed = new List<string>();
        internal int Applied, Deferred;
        internal StoreResult Store = StoreResult.Saved;
    }

    // Holds the edits made in one opening of Mod Options until they are accepted.
    internal sealed class Transaction
    {
        private readonly Dictionary<string, string> mEdits = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> mOriginal = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, SettingDef> mSettingsByKey = new Dictionary<string, SettingDef>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> mOpeningValues = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> mUnreadable = new Dictionary<string, bool>(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> mRequiredChanges = new Dictionary<string, bool>(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> mRemovedChanges = new Dictionary<string, bool>(StringComparer.Ordinal);

        internal string Current(SettingDef setting)
        {
            string value;
            if (mRemovedChanges.ContainsKey(setting.Key)) return setting.Default;
            return mEdits.TryGetValue(setting.Key, out value) ? value : StartingValue(setting);
        }

        // A sparse profile must not inherit the previous selection's menu display.
        internal void ShowMenuDefault(SettingDef setting)
        {
            mSettingsByKey[setting.Key] = setting;
            mOriginal[setting.Key] = SettingsStore.Pending(setting) ?? setting.Default;
        }

        private string StartingValue(SettingDef setting)
        {
            string value;
            if (mOriginal.TryGetValue(setting.Key, out value)) return value;
            mSettingsByKey[setting.Key] = setting;
            if (!Registry.TryReadValue(setting, out value))
            {
                mUnreadable[setting.Key] = true;
                value = setting.Default;
            }
            return mOriginal[setting.Key] = value;
        }

        // False when the owning mod could not report its current value, so the row cannot be edited safely.
        internal bool Readable(SettingDef setting)
        {
            StartingValue(setting);
            return !mUnreadable.ContainsKey(setting.Key);
        }

        internal bool EditValue(SettingDef setting, string text, out string problem)
        {
            string cleanValue;
            if (!ValueCodec.TryCleanValue(setting, text, out cleanValue, out problem) || !Registry.Validate(setting, cleanValue, out problem)) return false;
            StartingValue(setting);
            mEdits[setting.Key] = cleanValue;
            mRemovedChanges.Remove(setting.Key);
            mRequiredChanges.Remove(setting.Key);
            return true;
        }

        internal bool HasEdits
        {
            get
            {
                if (mRemovedChanges.Count > 0 || mRequiredChanges.Count > 0) return true;
                foreach (string key in mEdits.Keys)
                    if (IsStaged(mSettingsByKey[key])) return true;
                return false;
            }
        }

        internal void RetryPending(SettingDef setting)
        {
            string value = SettingsStore.Pending(setting), problem;
            if (value != null && EditValue(setting, value, out problem)) mRequiredChanges[setting.Key] = true;
        }

        // Marks a main menu change for removal when the checkmark is pressed.
        internal void ClearPending(SettingDef setting)
        {
            StartingValue(setting);
            mEdits.Remove(setting.Key);
            mRequiredChanges.Remove(setting.Key);
            mRemovedChanges[setting.Key] = true;
        }

        internal bool IsCleared(SettingDef setting)
        {
            return mRemovedChanges.ContainsKey(setting.Key);
        }

        // Stages the declared defaults of one mod on every page, and returns the rows whose default could not be staged.
        internal List<SettingDef> RestoreDefaults(ModDef mod)
        {
            List<SettingDef> failed = new List<SettingDef>();
            bool deferred = !SettingsStore.WorldLoaded;
            string problem;
            foreach (SettingDef setting in mod.AllRows())
            {
                if (!setting.HasValue || setting.ReadOnly || !Registry.CanStore(setting)) continue;
                if (!Readable(setting) || !EditValue(setting, setting.Default, out problem)) { failed.Add(setting); continue; }
                if (deferred && setting.Scope == SettingScope.Save) mRequiredChanges[setting.Key] = true;
            }
            return failed;
        }

        internal void Reload()
        {
            mOriginal.Clear();
            mUnreadable.Clear();
        }

        internal Dictionary<ModDef, bool> ChangedMods()
        {
            Dictionary<ModDef, bool> changed = new Dictionary<ModDef, bool>();
            foreach (SettingDef setting in Changes(null)) changed[setting.Mod] = true;
            return changed;
        }

        internal bool IsStaged(SettingDef setting)
        {
            string value;
            return mRemovedChanges.ContainsKey(setting.Key) || mRequiredChanges.ContainsKey(setting.Key)
                || (mEdits.TryGetValue(setting.Key, out value) && value != StartingValue(setting));
        }

        // True when accepting would write the options file: a global value or a main menu change.
        internal bool NeedsSave()
        {
            foreach (SettingDef setting in Changes(null))
                if (setting.Scope == SettingScope.Global || (setting.Scope == SettingScope.Save && !SettingsStore.WorldLoaded)) return true;
            return false;
        }

        // The .NET 3.5 compiler uses unavailable Thread members for yield iterators.
        private List<SettingDef> Changes(SettingDef only)
        {
            List<SettingDef> changes = new List<SettingDef>();
            if (only != null)
            {
                if (IsStaged(only)) changes.Add(only);
                return changes;
            }

            // Apply removals first, followed by retries and ordinary edits.
            foreach (string key in mRemovedChanges.Keys) changes.Add(mSettingsByKey[key]);
            foreach (string key in mRequiredChanges.Keys) changes.Add(mSettingsByKey[key]);
            foreach (KeyValuePair<string, string> edit in mEdits)
            {
                if (mRequiredChanges.ContainsKey(edit.Key)) continue;
                SettingDef setting = mSettingsByKey[edit.Key];
                if (edit.Value != StartingValue(setting)) changes.Add(setting);
            }
            return changes;
        }

        // Returns the strongest reload or restart need among values that now differ from when Mod Options opened.
        internal SettingRequires RestartNeed()
        {
            SettingRequires most = SettingRequires.None;
            foreach (KeyValuePair<string, string> pair in mOpeningValues)
            {
                SettingDef setting = mSettingsByKey[pair.Key];
                SettingRequires need = setting.Requires == SettingRequires.Reload && !SettingsStore.WorldLoaded ? SettingRequires.None : setting.Requires;
                if (need > most && StartingValue(setting) != pair.Value) most = need;
            }
            return most;
        }

        // Checks every edit, then applies the ones that passed, writes the options file once and tells the mods; failed edits stay pending.
        internal CommitResult SaveChanges(SettingDef only, ProfileBook profiles)
        {
            CommitResult result = new CommitResult();
            bool deferred = !SettingsStore.WorldLoaded;
            bool useProfile = profiles != null && !profiles.Unavailable;
            List<SettingDef> ready = new List<SettingDef>();
            List<KeyValuePair<SettingDef, string>> globals = new List<KeyValuePair<SettingDef, string>>();
            List<KeyValuePair<SettingDef, string>> pending = new List<KeyValuePair<SettingDef, string>>();
            if (only == null)
                foreach (string key in new List<string>(mEdits.Keys))
                    if (!IsStaged(mSettingsByKey[key])) mEdits.Remove(key);
            foreach (SettingDef setting in Changes(only))
            {
                string value = Current(setting), problem = null;
                bool cleared = mRemovedChanges.ContainsKey(setting.Key);
                bool later = deferred && setting.Scope == SettingScope.Save;
                if (!Registry.IsCurrent(setting)) problem = McmText.Ui("ModGone", "the mod is no longer available");
                else if (!cleared && Registry.Validate(setting, value, out problem) && !later && setting.Owner != SettingOwner.Mcm && Registry.BindingFor(setting) == null)
                    problem = McmText.Ui("ModNotReady", "the mod is not ready to receive this setting");
                if (problem != null) { result.Failed.Add(McmText.ModName(setting.Mod) + " / " + McmText.Name(setting) + ": " + problem); continue; }
                ready.Add(setting);
                if (later) pending.Add(new KeyValuePair<SettingDef, string>(setting, useProfile || cleared ? null : value));
                else if (setting.Scope == SettingScope.Global) globals.Add(new KeyValuePair<SettingDef, string>(setting, value));
            }
            if (profiles != null && result.Failed.Count > 0) return result;
            Dictionary<string, string> updated = null;
            string data = profiles == null ? null : profiles.PrepareProfile(this, ready, out updated);
            if (globals.Count > 0 || pending.Count > 0 || data != null)
            {
                if (SettingsStore.Locked) result.Store = StoreResult.Locked;
                else if (!SettingsStore.FitsInStorage(globals, pending, data)) result.Store = StoreResult.Full;
                if (result.Store != StoreResult.Saved) return result;
            }
            McmAction undo = useProfile && ready.Count > 0 ? SettingsStore.RememberValues(ready) : null;
            List<SettingDef> changed = new List<SettingDef>();
            List<SettingDef> applied = new List<SettingDef>(ready.Count);
            foreach (SettingDef setting in ready)
            {
                string value = Current(setting), problem;
                bool later = deferred && setting.Scope == SettingScope.Save;
                if (later)
                {
                    if (useProfile || mRemovedChanges.ContainsKey(setting.Key)) SettingsStore.ClearPending(setting); else SettingsStore.WritePending(setting, value);
                    result.Deferred++;
                }
                else
                {
                    if (setting.Owner != SettingOwner.Mcm && !Registry.SendValueToMod(setting, value, out problem))
                    {
                        result.Failed.Add(McmText.ModName(setting.Mod) + " / " + McmText.Name(setting) + ": " + problem);
                        continue;
                    }
                    if (setting.Owner == SettingOwner.Mcm || setting.Scope != SettingScope.Session) SettingsStore.Write(setting, value);
                    if (setting.Scope == SettingScope.Save) SettingsStore.RemoveReplacedChange(setting);
                    changed.Add(setting);
                    result.Applied++;
                }
                applied.Add(setting);
            }

            if (undo == null || result.Failed.Count == 0)
                result.Store = SettingsStore.Persist(result.Failed.Count == 0 ? data : null);
            if (undo != null && (result.Store != StoreResult.Saved || result.Failed.Count > 0))
            {
                undo();
                // Other mods own their setters. Attempt to restore them in reverse order.
                for (int index = changed.Count - 1; index >= 0; index--)
                {
                    SettingDef setting = changed[index];
                    string problem;
                    if (setting.Owner != SettingOwner.Mcm && !Registry.SendValueToMod(setting, StartingValue(setting), out problem))
                        result.Failed.Add(McmText.Name(setting) + ": " + McmText.Ui("RestoreFailed", "Could not restore the previous value."));
                }
                result.Applied = result.Deferred = 0;
                return result;
            }
            if (useProfile && result.Store == StoreResult.Saved) profiles.ConfirmProfile(updated);
            foreach (SettingDef setting in applied)
            {
                string value = Current(setting);
                bool later = deferred && setting.Scope == SettingScope.Save;
                if (!mOpeningValues.ContainsKey(setting.Key)) mOpeningValues[setting.Key] = StartingValue(setting);
                mOriginal[setting.Key] = later && !useProfile ? SettingsStore.Pending(setting) ?? setting.Default : value;
                mEdits.Remove(setting.Key);
                mRemovedChanges.Remove(setting.Key);
                mRequiredChanges.Remove(setting.Key);
            }
            foreach (SettingDef setting in changed) Registry.NotifyChanged(setting.Mod.Id, setting.Id);
            return result;
        }
    }
}
