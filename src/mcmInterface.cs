using Sims3.SimIFace;
using System.Reflection;

[assembly: Tunable]
[assembly: PersistableStatic]
[assembly: AssemblyTitle("Mod Configuration Menu")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace ModConfigurationMenu.Core
{
    using global::Sims3.SimIFace;
    using global::Sims3.UI;
    using global::ModConfigurationMenu.Configuration;
    using global::ModConfigurationMenu.UI;

    // The game runs this static constructor once when it applies MCM's kInstantiator tuning.
    public static class McmBootstrap
    {
        [Tunable] public static bool kInstantiator = false;

        private static bool sSaveScheduled;

        static McmBootstrap()
        {
            World.OnWorldLoadStartedEventHandler += delegate { Safe.Run(McmDialog.CloseIfOpen); SettingsStore.OnWorldLoadStarted(); };
            World.OnWorldLoadFinishedEventHandler += OnWorldLoadFinished;
            World.OnWorldQuitEventHandler += delegate
            {
                Safe.Run(McmDialog.CloseIfOpen);
                Safe.Run(delegate { LoadSaveManager.ObjectGroupSaving -= OnSaving; });
                sSaveScheduled = false;
                Safe.Run(SettingsStore.OnWorldQuit);
            };
            PopupMenu.OnOptionsMenuPreAddCallback += MenuInjector.OnPreAdd;
            foreach (string action in new string[] { "CreateProfile", "RenameProfile", "DeleteProfile" })
                Registry.RegisterAction(McmSelf.ModId, action, McmDialog.ManageProfile);
        }

        // Reads declarations and the save's copy, then applies kept values and announces them once every mod has finished loading.
        private static void OnWorldLoadFinished(object sender, System.EventArgs eventArgs)
        {
            sSaveScheduled = false;
            Safe.Run(Registry.DiscoverForWorld);
            ExternalAdapter.RetryMissing();
            bool settingsLoaded = Safe.Run(SettingsStore.OnWorldLoadFinished);
            Safe.Run(delegate
            {
                LoadSaveManager.ObjectGroupSaving -= OnSaving;
                LoadSaveManager.ObjectGroupSaving += OnSaving;
            });
            int generation = SettingsStore.Generation;
            RunLater(delegate
            {
                if (generation != SettingsStore.Generation || !SettingsStore.WorldLoaded) return;
                Registry.ApplyAllStored(false);
                if (settingsLoaded) Registry.NotifyAllLoaded();
            });
        }

        // The game raises this while it writes a save, before MCM's save copy is stored with it.
        private static void OnSaving(IScriptObjectGroup group)
        {
            if (sSaveScheduled || !SettingsStore.WorldLoaded) return;
            if (!Safe.Run(Registry.OnWorldSaving)) return;
            int generation = SettingsStore.Generation;
            sSaveScheduled = true;
            if (!Safe.Run(delegate
            {
                RunLater(delegate
                {
                    if (generation != SettingsStore.Generation) return;
                    sSaveScheduled = false;
                    if (SettingsStore.WorldLoaded) SettingsStore.Persist();
                });
            })) sSaveScheduled = false;
        }

        internal static void RunLater(McmAction action)
        {
            Simulator.AddObject(new OneShotFunctionTask(delegate { action(); }));
        }
    }
}

namespace ModConfigurationMenu.UI
{
    using global::System;
    using global::System.Collections;
    using global::System.Collections.Generic;
    using global::System.Reflection;
    using global::Sims3.SimIFace;
    using global::Sims3.UI;
    using global::Sims3.UI.GameEntry;
    using global::ModConfigurationMenu.Configuration;
    using global::ModConfigurationMenu.Core;

    internal static class MenuInjector
    {
        private const uint PopupContainer = 0x3960C000;
        private const uint PopupGrid = 0x3960C001;
        private const uint PopupItemText = 2;
        private const float PopupRowHeight = 33f;
        private const string PopupItemLayout = "PopupMenuItem";
        private const string PopupItemTag = "Sims3.UI.PopupMenu+MenuItem";

        private static bool sPending;

        // The options popup asks about its first row before it opens; MCM adds its row once the popup is shown.
        internal static void OnPreAdd(int index, ref bool enable, ref string disabledTooltip)
        {
            if (index != 0 || sPending) return;
            sPending = true;
            McmBootstrap.RunLater(delegate { sPending = false; AddMenuEntry(); });
        }

        // Adds the Mod Options row to the open popup menu at the row chosen in Menu Position, after the native Options row by default.
        private static void AddMenuEntry()
        {
            WindowBase modal = UIManager.GetModalWindow();
            if (modal == null) return;
            ItemGrid grid = modal.GetChildByID(PopupGrid, true) as ItemGrid;
            Window container = modal.GetChildByID(PopupContainer, true) as Window;
            if (grid == null || container == null) return;
            List<ItemGridCellItem> items = grid.Items;
            if (items.Count == 0 || items[0].mTag == null || items[0].mTag.GetType().FullName != PopupItemTag) return;
            foreach (ItemGridCellItem item in items)
                if (item.mWin != null && item.mWin.Tag is McmRowTag) return;

            bool inWorld = PuckCommon.OptionsMenuActive;
            int anchor = FindRow(items, inWorld ? "Ui/Caption/Options:Options" : "Ui/Caption/MainMenu:Options");
            if (anchor < 0 && !inWorld) return;
            if (anchor < 0) anchor = items.Count - 1;
            anchor = McmSelf.MenuPosition(items.Count + 1, anchor + 2) - 2;

            object inertTag = Activator.CreateInstance(items[0].mTag.GetType());
            Layout layout = UIManager.LoadLayout(ResourceKey.CreateUILayoutKey(PopupItemLayout, 0u));
            Window row = layout == null ? null : layout.GetWindowByExportID(1) as Window;
            if (row == null) return;
            Text caption = row.GetChildByID(PopupItemText, false) as Text;
            if (caption != null) caption.Caption = inWorld ? McmText.Ui("MenuEntryInWorld", "Mod Options...") : McmText.Ui("MenuEntry", "Mod Options");

            float rowHeight = grid.CellArea.y > 0f ? grid.CellArea.y : PopupRowHeight;
            grid.VisibleRows = grid.VisibleRows + 1;
            Rect gridArea = grid.Area;
            grid.Area = new Rect(gridArea.TopLeft.x, gridArea.TopLeft.y, gridArea.BottomRight.x, gridArea.BottomRight.y + rowHeight);
            Rect menuArea = container.Area;
            container.Area = new Rect(menuArea.TopLeft.x, menuArea.TopLeft.y - rowHeight, menuArea.BottomRight.x, menuArea.BottomRight.y);
            grid.AddItem(new ItemGridCellItem(row, inertTag));

            List<KeyValuePair<WindowBase, int>> rank = new List<KeyValuePair<WindowBase, int>>();
            for (int index = 0; index < items.Count; index++)
                if (items[index].mWin != null) rank.Add(new KeyValuePair<WindowBase, int>(items[index].mWin, index <= anchor ? 2 * index : 2 * index + 2));
            rank.Add(new KeyValuePair<WindowBase, int>(row, 2 * anchor + 1));
            if (anchor < items.Count - 1) grid.Sort(false, new RankComparer(rank), false);
            row.Tag = new McmRowTag();
            WidenMenu(grid, container, caption);

            grid.ItemClicked -= OnItemClicked;
            grid.ItemClicked += OnItemClicked;
        }

        private static int FindRow(List<ItemGridCellItem> items, string key)
        {
            string wanted = Responder.Instance.LocalizationModel.LocalizeString(key);
            if (string.IsNullOrEmpty(wanted)) return -1;
            for (int index = 0; index < items.Count; index++)
            {
                if (items[index].mWin == null) continue;
                Text text = items[index].mWin.GetChildByID(PopupItemText, false) as Text;
                if (text != null && text.Caption == wanted) return index;
            }
            return -1;
        }

        private sealed class RankComparer : IComparer
        {
            private readonly List<KeyValuePair<WindowBase, int>> mRank;
            internal RankComparer(List<KeyValuePair<WindowBase, int>> rank) { mRank = rank; }

            public int Compare(object left, object right) { return RankOf(left).CompareTo(RankOf(right)); }

            private int RankOf(object window)
            {
                foreach (KeyValuePair<WindowBase, int> pair in mRank) if ((object)pair.Key == window) return pair.Value;
                return int.MaxValue;
            }
        }

        // Widens the popup when the localized entry is longer than the native rows.
        private static void WidenMenu(ItemGrid grid, Window container, Text caption)
        {
            List<ItemGridCellItem> menuItems = grid.Items;
            if (caption == null || menuItems.Count == 0 || menuItems[0].mWin == null) return;
            Text first = menuItems[0].mWin.GetChildByID(PopupItemText, false) as Text;
            if (first == null) return;
            float available = first.Area.Width;
            caption.AutoSize(false);
            float extraWidth = caption.Area.Width - available;
            if (extraWidth <= 0f) return;
            foreach (ItemGridCellItem item in grid.Items)
            {
                WindowBase itemWindow = item.mWin;
                if (itemWindow == null) continue;
                itemWindow.Area = new Rect(itemWindow.Area.TopLeft.x, itemWindow.Area.TopLeft.y, itemWindow.Area.BottomRight.x + extraWidth, itemWindow.Area.BottomRight.y);
            }
            grid.CellArea = new Vector2(grid.CellArea.x + extraWidth, grid.CellArea.y);
            grid.Area = new Rect(grid.Area.TopLeft.x, grid.Area.TopLeft.y, grid.Area.BottomRight.x + extraWidth, grid.Area.BottomRight.y);
            container.Area = new Rect(container.Area.TopLeft.x, container.Area.TopLeft.y, container.Area.BottomRight.x + extraWidth, container.Area.BottomRight.y);
        }

        private static void OnItemClicked(ItemGrid sender, ItemGridCellClickEvent clicked)
        {
            if (clicked.mWin == null || !(clicked.mWin.Tag is McmRowTag)) return;
            sender.ItemClicked -= OnItemClicked;
            McmSelf.CountMenuRows(sender.Items.Count);
            Audio.StartSound("ui_secondary_button");
            PopupMenu.CloseOptions();
            McmBootstrap.RunLater(McmDialog.Show);
        }

        private sealed class McmRowTag { }
    }

    internal sealed class McmDialog : ModalDialog
    {
        private static McmDialog sCurrent;
        private static bool sActionRunning;
        private static readonly Dictionary<string, string> sLastTab = new Dictionary<string, string>(StringComparer.Ordinal);

        private const float TabSpacing = 1f;
        private const float TabMinWidth = 90f;
        private const float TabMaxWidth = 200f;
        private const float TabTextPadding = 36f;
        private const float VersionRoom = 80f;
        private const float VersionGap = 6f;
        private const float IconGap = 8f;
        private const int MaxNoteLines = 4;
        private const int ShownErrors = 3;
        private const uint SearchLength = 64;
        private const uint NumberLength = 32;
        private const uint DimAlpha = 0x80000000u;
        private const uint InternalGrid = 0x05820671;

        private readonly Dictionary<string, int> mScroll = new Dictionary<string, int>(StringComparer.Ordinal);
        private float mDescriptionLineHeight = 14f, mDescriptionPadding = 2f, mGridTop;
        private bool mMeasured, mCanMeasureText;
        private Grid mRows;

        private Transaction mMenuEdits = new Transaction();
        private readonly ProfileBook mProfiles = ProfileBook.Open();
        private bool mManualEdits;
        private readonly List<McmAction> mCleanup = new List<McmAction>();
        private readonly List<McmAction> mRowCleanup = new List<McmAction>();
        private readonly List<McmAction> mTabCleanup = new List<McmAction>();
        private readonly List<Layout> mTabLayouts = new List<Layout>();
        private readonly List<Layout> mRowLayouts = new List<Layout>();
        private readonly List<Layout> mCellLayouts = new List<Layout>();
        private bool mRedrawQueued;
        private readonly Dictionary<string, string> mInvalidEntries = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly List<SettingDef> mPages = new List<SettingDef>();
        private List<ModDef> mMods = new List<ModDef>();
        private Dictionary<ModDef, string> mNames = new Dictionary<ModDef, string>();
        private int mNamesVersion = -1;
        private ModDef mMod;
        private TabDef mTab;
        private int mTabOffset;
        private bool mOwnsSpeedLock;
        private readonly NativeStyle mStyle = new NativeStyle();
        private bool mStarted, mStopped, mBusy;

        private Text mTitle, mModTitle, mModVersion, mModInfo, mStatus, mSearchHint, mPageTitle, mListEmpty, mMeasureLabel;
        private Window mModIcon;
        private Rect mTitleArea, mVersionArea, mInfoArea, mIconArea, mStatusArea;
        private readonly List<Text> mChangeMarkers = new List<Text>();
        private readonly List<Layout> mMeasurementLayouts = new List<Layout>();
        private readonly Dictionary<string, int> mLines = new Dictionary<string, int>(StringComparer.Ordinal);
        private TextEdit mSearch;
        private ItemGrid mModList, mSettings;
        private Window mTabStrip;
        private Button mTabPrev, mTabNext, mPageBack, mRestore, mAccept, mCancel, mSort;
        private Window mContent;
        private Rect mGridArea, mContentArea;
        private bool mCollapsed;

        // Opens Mod Options unless it is already open; every cleanup step runs even if an earlier one fails.
        internal static void Show()
        {
            if (sCurrent != null || !ModalDialog.EnableModalDialogs || UIManager.GetModalWindow() != null) return;
            Registry.EnsureDiscovered();
            McmDialog dialog = new McmDialog();
            try
            {
                if (dialog.mModalDialogWindow == null) return;
                sCurrent = dialog;
                dialog.FindControls();
                dialog.Populate();
                dialog.mStarted = true;
                dialog.StartModal();
            }
            finally
            {
                sCurrent = null;
                if (dialog.mStarted) Safe.Run(dialog.StopModal);
                Safe.Run(dialog.Release);
                Safe.Run(dialog.SaveNavigation);
                dialog.Dispose();
            }
        }

        private static bool Consent(string prompt)
        {
            return TwoButtonDialog.Show(prompt, McmText.Ui("Yes", "Yes"), McmText.Ui("No", "No"));
        }

        private const float ProfileLeft = (UiIds.RowWidth - 419f) / 2f;
        private const float ProfileRight = UiIds.RowWidth - ProfileLeft;

        private Window ProfilePicker(SettingDef setting)
        {
            Window row = LoadExport(Layouts.RowChoice);
            SetRowCaption(row, setting, true);
            row.GetChildByID(UiIds.RowPending, true).Visible = false;
            ComboBox combo = row.GetChildByID(UiIds.RowCombo, true) as ComboBox;
            row.GetChildByID(UiIds.RowLabel, true).Area = new Rect(ProfileLeft, 0f, ProfileLeft + 146f, 23f);
            combo.Area = new Rect(ProfileLeft + 154f, 2f, ProfileRight, 32f);
            combo.ValueList.Clear();
            for (int profileIndex = 0; profileIndex < mProfiles.Count; profileIndex++)
                combo.ValueList.Add(mProfiles.Name(profileIndex), mProfiles.Name(profileIndex));
            combo.CurrentSelection = (uint)mProfiles.Active;
            combo.VisibleValuesCount = (uint)Math.Min(mProfiles.Count, UiIds.ComboRows);
            combo.Enabled = !mProfiles.Unavailable && mProfiles.Count > 1;
            UIEventHandler<UISelectionChangeEventArgs> changed = delegate(WindowBase sender, UISelectionChangeEventArgs eventArgs)
            {
                int index = (int)eventArgs.NewIndex;
                if (mBusy || index < 0 || index >= mProfiles.Count || index == mProfiles.Active) return;
                mBusy = true;
                RunAfterEvent(delegate
                {
                    try
                    {
                        if (mManualEdits && (mMenuEdits.HasEdits || mInvalidEntries.Count != 0)
                            && !Consent(McmText.Ui("SwitchConfirm", "Discard your unconfirmed changes and switch profiles?"))) return;
                        if (mStopped || sCurrent != this) return;
                        mProfiles.Select(index);
                        PreviewSelected();
                    }
                    finally
                    {
                        mBusy = false;
                        if (!mStopped && sCurrent == this) RedrawRows();
                    }
                });
            };
            combo.SelectionChange += changed;
            mRowCleanup.Add(delegate { combo.SelectionChange -= changed; });
            return row;
        }

        private void PreviewSelected()
        {
            mMenuEdits = new Transaction();
            mInvalidEntries.Clear();
            mManualEdits = false;
            int skipped = mProfiles.Preview(mMenuEdits);
            if (skipped > 0) ShowNotice(McmText.Ui("Title", "Mod Options"),
                McmText.Ui("ProfileSkipped", "Some settings are unavailable and could not be loaded."));
            FillModList();
        }

        internal static void ManageProfile(string action)
        {
            McmDialog dialog = sCurrent;
            if (dialog == null || dialog.mStopped || dialog.mBusy || dialog.mProfiles.Unavailable) return;
            dialog.mBusy = true;
            try { dialog.EditProfile(action); }
            finally { dialog.mBusy = false; }
        }

        private void EditProfile(string action)
        {
            string name = mProfiles.Name(mProfiles.Active);
            if (mInvalidEntries.Count > 0 && action == "CreateProfile")
            {
                ShowMessage(McmText.Ui("FixValues", "Please check the following settings and try again."), new List<string>(mInvalidEntries.Values));
                return;
            }
            if (action == "DeleteProfile")
            {
                if (mManualEdits && (mMenuEdits.HasEdits || mInvalidEntries.Count != 0)
                    && !Consent(McmText.Ui("SwitchConfirm", "Discard your unconfirmed changes and switch profiles?"))) return;
                if (mStopped || sCurrent != this || mProfiles.Active == 0 || !Consent(string.Format(McmText.Ui("DeleteConfirm",
                    "Are you sure you want to delete \"{0}\"?"), name)) || mStopped || sCurrent != this) return;
                if (mProfiles.Delete()) PreviewSelected();
                return;
            }
            bool rename = action == "RenameProfile";
            if (rename && mProfiles.Active == 0) return;
            string prompt = rename ? McmText.Ui("RenamePrompt", "Enter a new name for this profile.")
                : McmText.Ui("CreatePrompt", "Enter a name for this profile.");
            if (!ModalDialog.EnableModalDialogs) return;
            string input = StringInputDialog.Show(McmText.Ui("ProfilesTitle", "Profiles"), prompt, rename ? name : "",
                ProfileBook.NameLength, ThumbnailKey.kInvalidThumbnailKey, new Vector2(-1f, -1f),
                StringInputDialog.Validation.None, false, PauseMode.PauseSimulator, false, true);
            if (input == null || mStopped || sCurrent != this) return;
            input = input.Trim();
            string error = mProfiles.NameError(input, rename);
            if (error != null) { ShowNotice(McmText.Ui("ProfilesTitle", "Profiles"), error); return; }
            if (rename) mProfiles.Rename(input);
            else mProfiles.Create(input, mMenuEdits);
        }


        // Closes the window at a world transition; an action still waiting to run is obsolete by then.
        internal static void CloseIfOpen()
        {
            sActionRunning = false;
            if (sCurrent != null) sCurrent.StopModal();
        }

        private static void RefreshIfOpen()
        {
            McmDialog dialog = sCurrent;
            if (dialog == null || dialog.mStopped) return;
            dialog.mMenuEdits.Reload();
            dialog.RedrawRows();
        }

        private McmDialog()
            : base(Layouts.Dialog, 1, true, PauseMode.PauseTask, null)
        {
        }

        private void FindControls()
        {
            Dialog dialog = mModalDialogWindow;
            mTitle = dialog.GetChildByID(UiIds.Title, true) as Text;
            mModTitle = dialog.GetChildByID(UiIds.ModTitle, true) as Text;
            mModInfo = dialog.GetChildByID(UiIds.ModInfo, true) as Text;
            mModVersion = dialog.GetChildByID(UiIds.ModVersion, true) as Text;
            mModIcon = dialog.GetChildByID(UiIds.ModIcon, true) as Window;
            mStatus = dialog.GetChildByID(UiIds.Status, true) as Text;
            mSearchHint = dialog.GetChildByID(UiIds.SearchHint, true) as Text;
            mListEmpty = dialog.GetChildByID(UiIds.ListEmpty, true) as Text;
            mPageTitle = dialog.GetChildByID(UiIds.PageTitle, true) as Text;
            mSearch = dialog.GetChildByID(UiIds.Search, true) as TextEdit;
            mModList = dialog.GetChildByID(UiIds.ModList, true) as ItemGrid;
            mSettings = dialog.GetChildByID(UiIds.Settings, true) as ItemGrid;
            mTabStrip = dialog.GetChildByID(UiIds.TabStrip, true) as Window;
            mTabPrev = dialog.GetChildByID(UiIds.TabPrev, true) as Button;
            mTabNext = dialog.GetChildByID(UiIds.TabNext, true) as Button;
            mPageBack = dialog.GetChildByID(UiIds.PageBack, true) as Button;
            mRestore = dialog.GetChildByID(UiIds.Restore, true) as Button;
            mAccept = dialog.GetChildByID(UiIds.Accept, true) as Button;
            mCancel = dialog.GetChildByID(UiIds.Cancel, true) as Button;
            mSort = dialog.GetChildByID(UiIds.Sort, true) as Button;
            mContent = dialog.GetChildByID(UiIds.ContentPanel, true) as Window;

            OkayID = UiIds.Accept;
            CancelID = UiIds.Cancel;
            mTitle.Caption = McmText.Ui("Title", "Mod Options");
            mSearchHint.Caption = McmText.Ui("SearchPlaceholder", "Search mods...");
            mSearch.MaxTextLength = SearchLength;
            mRestore.Caption = McmText.Ui("RestoreDefaults", "Restore Defaults");
            mGridArea = mSettings.Area;
            mTitleArea = LowerHeader(mModTitle.Area);
            mVersionArea = LowerHeader(mModVersion.Area);
            mInfoArea = mModInfo.Area;
            mIconArea = mModIcon.Area;
            mStatusArea = mStatus.Area;
            mRows = mSettings.GetChildByID(InternalGrid, true) as Grid;
            mContentArea = mContent.Area;
            Layout probe = UIManager.LoadLayoutAndAddToWindow(Key(Layouts.RowLabel), mContent);
            mMeasurementLayouts.Add(probe);
            probe.GetWindowByExportID(1).Visible = false;
            mMeasureLabel = probe.GetWindowByExportID(1).GetChildByID(UiIds.RowNote, true) as Text;
            mStyle.Apply(dialog, mModList, mSearchHint);
            mTabPrev.Caption = "<";
            mTabNext.Caption = ">";
            mPageBack.Caption = McmText.Ui("Back", "< Back");
            mAccept.TooltipText = McmText.Ui("AcceptTip", "Accept");
            mCancel.TooltipText = McmText.Ui("CancelTip", "Cancel");
            mModInfo.Caption = "";
            HideHeaderControls();

            ConnectButton(mAccept, OnAcceptClick);
            ConnectButton(mCancel, OnCancelClick);
            ConnectButton(mRestore, OnRestoreClick);
            ConnectButton(mTabPrev, OnTabPrevClick);
            ConnectButton(mTabNext, OnTabNextClick);
            ConnectButton(mPageBack, OnBackClick);
            UpdateSortButton();
            ConnectButton(mSort, OnSortClick);
            mSearch.TextChange += OnSearchChange;
            mCleanup.Add(delegate { mSearch.TextChange -= OnSearchChange; });
            mModList.ItemClicked += OnModClicked;
            mCleanup.Add(delegate { mModList.ItemClicked -= OnModClicked; });
            Responder.Instance.GameStateChanging += OnGameStateChanging;
            mCleanup.Add(delegate { Responder.Instance.GameStateChanging -= OnGameStateChanging; });
        }

        private void ConnectButton(Button button, UIEventHandler<UIButtonClickEventArgs> handler)
        {
            button.Click += handler;
            mCleanup.Add(delegate { button.Click -= handler; });
        }

        protected override void Pause()
        {
            ISimClockSpeedModel clock = Responder.Instance.ClockSpeedModel;
            if (clock != null && !clock.GameSpeedLocked && clock.CurrentGameSpeed != Gameflow.GameSpeed.Pause)
            {
                clock.LockGameSpeed(Gameflow.GameSpeed.Pause);
                mOwnsSpeedLock = true;
            }
            base.Pause();
        }

        protected override void StopModal()
        {
            if (mStopped || !mStarted) return;
            mStopped = true;
            try { base.StopModal(); }
            finally { ReleaseSpeedLock(); }
        }

        private void ReleaseSpeedLock()
        {
            if (!mOwnsSpeedLock) return;
            mOwnsSpeedLock = false;
            ISimClockSpeedModel clock = Responder.Instance.ClockSpeedModel;
            if (clock != null) clock.UnlockGameSpeed();
        }

        private void Release()
        {
            Safe.Run(delegate { RunAll(mCleanup); });
            Safe.Run(ClearRows);
            Safe.Run(ClearTabs);
            Safe.Run(delegate { mModList.Clear(); Shutdown(mCellLayouts); });
            Safe.Run(delegate { Shutdown(mMeasurementLayouts); });
            Safe.Run(mStyle.Dispose);
        }

        // Keeps the selected mod and sort order, written once when Mod Options closes.
        private void SaveNavigation()
        {
            if (McmSelf.RememberLastMod && mMod != null && !mMod.Rejected && mMod.Id != null) McmSelf.LastMod = mMod.Id;
            SettingsStore.Persist();
        }

        private static void RunAll(List<McmAction> actions)
        {
            foreach (McmAction action in actions) action();
            actions.Clear();
        }

        private void OnGameStateChanging(Responder.GameSubState previous, Responder.GameSubState next)
        {
            StopModal();
        }

        public override void OnTriggerOk() { if (!mBusy) AcceptChanges(); }

        public override void OnTriggerCancel() { if (!mBusy) StopModal(); }

        public override void OnTriggerForward() { if (!mBusy) MoveToMod(1); }

        public override void OnTriggerBackward() { if (!mBusy) MoveToMod(-1); }

        // Moves the selection to the next or previous mod in the list.
        private void MoveToMod(int step)
        {
            if (mMods.Count == 0) return;
            int index = mMods.IndexOf(mMod) + step;
            if (index < 0 || index >= mMods.Count) return;
            RememberScroll();
            mModList.SelectedItem = index;
            mModList.MakeItemVisible(index);
            SelectMod(mMods[index]);
        }

        private void OnAcceptClick(WindowBase sender, UIButtonClickEventArgs eventArgs) { AcceptChanges(); }

        private void OnCancelClick(WindowBase sender, UIButtonClickEventArgs eventArgs) { if (!mBusy) StopModal(); }

        // Applies every pending edit, after asking before an unreadable options copy is replaced.
        private void AcceptChanges()
        {
            if (mStopped || mBusy || sActionRunning) return;
            if (mInvalidEntries.Count > 0)
            {
                Audio.StartSound("ui_error");
                ShowMessage(McmText.Ui("FixValues", "Please check the following settings and try again."), new List<string>(mInvalidEntries.Values));
                return;
            }
            if ((!mMenuEdits.NeedsSave() && !mProfiles.Dirty) || !SettingsStore.Locked) { Finish(); return; }
            mBusy = true;
            RunAfterEvent(delegate
            {
                try
                {
                    if (!Consent(McmText.Ui("ReplaceUnreadable",
                        "Mod Options could not read the mod settings stored in your game options. Replace them with the settings shown here?"))) return;
                    SettingsStore.Unlock();
                    Finish();
                }
                finally { mBusy = false; }
            });
        }

        // Closes when everything was applied; otherwise stays open with the failed edits still pending.
        private void Finish()
        {
            CommitResult result = mMenuEdits.SaveChanges(null, mProfiles);
            string problems = Problems(result);
            if (result.Failed.Count > 0 || result.Store != StoreResult.Saved)
            {
                Audio.StartSound("ui_error");
                RedrawRows();
                ShowNotice(McmText.Ui("Title", "Mod Options"), problems);
                return;
            }
            SettingRequires need = mMenuEdits.RestartNeed();
            StopModal();
            string title = McmText.Ui("Title", "Mod Options");
            List<string> lines = new List<string>();
            if (problems != null) lines.Add(problems);
            if (need == SettingRequires.Restart)
            {
                title = McmText.Ui("RestartTitle", "Restart Required");
                lines.Add(McmText.Ui("RestartText", "Some changes will take effect the next time you start The Sims 3."));
            }
            else if (need == SettingRequires.Reload)
            {
                title = McmText.Ui("ReloadTitle", "Reload Required");
                lines.Add(McmText.Ui("ReloadText", "Some changes will take effect the next time you load your game."));
            }
            if (lines.Count > 0) ShowNotice(title, string.Join("\n\n", lines.ToArray()));
        }

        // Describes what could not be applied or saved, or returns null when everything was.
        private static string Problems(CommitResult result)
        {
            List<string> parts = new List<string>();
            if (result.Store == StoreResult.Full)
                parts.Add(McmText.Ui("StoreFull", "There is not enough room left in your game options to save these changes, so nothing was changed."));
            else if (result.Store == StoreResult.Locked)
                parts.Add(McmText.Ui("StoreLocked", "Mod Options could not read the mod settings stored in your game options, so nothing was changed."));
            else if (result.Store == StoreResult.Failed)
                parts.Add(McmText.Ui("StoreFailed",
                    "Your mod settings could not be saved."));
            if (result.Failed.Count > 0)
            {
                parts.Add(McmText.Ui("SomeNotApplied", "These changes could not be applied and remain pending:") + "\n" + string.Join("\n", result.Failed.ToArray()));
                if (result.Applied + result.Deferred > 0) parts.Add(McmText.Ui("OthersApplied", "Your other changes were applied."));
            }
            return parts.Count == 0 ? null : string.Join("\n\n", parts.ToArray());
        }

        private static void ShowMessage(string heading, List<string> lines)
        {
            ShowNotice(McmText.Ui("Title", "Mod Options"), heading + "\n" + string.Join("\n", lines.ToArray()));
        }

        private static void ShowNotice(string title, string message)
        {
            McmBootstrap.RunLater(delegate { SimpleMessageDialog.Show(title, message); });
        }

        private void Populate()
        {
            mSearch.Caption = "";
            UpdateSearchHint();
            FillModList();
        }

        private void UpdateSearchHint()
        {
            mSearchHint.Visible = string.IsNullOrEmpty(mSearch.Caption);
        }

        private string SearchText()
        {
            return (mSearch.Caption ?? "").Trim();
        }

        private string NameOf(ModDef mod)
        {
            if (mNamesVersion != Registry.Version)
            {
                mNames = new Dictionary<ModDef, string>();
                mNamesVersion = Registry.Version;
            }
            string name;
            if (!mNames.TryGetValue(mod, out name)) mNames[mod] = name = McmText.ModName(mod);
            return name;
        }

        // Lists the mods that match the search in the chosen order; when the open mod no longer matches, the first match opens.
        private void FillModList()
        {
            string filter = SearchText();
            List<ModDef> all = Registry.Listed();
            bool descending = McmSelf.SortDescending;
            mMods = new List<ModDef>();
            for (int index = 0; index < all.Count; index++)
            {
                ModDef mod = all[descending ? all.Count - 1 - index : index];
                if (IsShown(mod) && McmText.ContainsIgnoringCase(NameOf(mod), filter)) mMods.Add(mod);
            }
            mModList.Clear();
            mChangeMarkers.Clear();
            Shutdown(mCellLayouts);
            string wanted = mMod == null && McmSelf.RememberLastMod ? McmSelf.LastMod : null;
            int selected = -1;
            for (int index = 0; index < mMods.Count; index++)
            {
                ModDef mod = mMods[index];
                Window cell = LoadInto(Layouts.ModCell, mCellLayouts);
                Text label = cell.GetChildByID(UiIds.RowLabel, true) as Text;
                label.Caption = mod.Rejected ? string.Format(McmText.Ui("RejectedEntry", "{0} (not loaded)"), NameOf(mod)) : NameOf(mod);
                if (mod.Rejected) Dim(label);
                mChangeMarkers.Add(cell.GetChildByID(UiIds.RowMark, true) as Text);
                mModList.AddItem(new ItemGridCellItem(cell, mod));
                if (mod == mMod || (wanted != null && !mod.Rejected && mod.Id == wanted)) selected = index;
            }
            UpdateMarks();
            ShowListMessage(mMods.Count > 0 ? null : all.Count == 0
                ? McmText.Ui("NoModsShort", "No mods to configure.")
                : McmText.Ui("NoMatchingMods", "No matching mods."));
            if (all.Count == 0)
            {
                SelectMod(null);
                ShowStatus(McmText.Ui("NoMods", "No installed mod has declared settings for Mod Options."));
                return;
            }
            if (mMods.Count == 0) return;
            bool keep = selected >= 0 && mMods[selected] == mMod;
            if (selected < 0) selected = FirstUsable();
            mModList.SelectedItem = selected;
            mModList.MakeItemVisible(selected);
            if (!keep) SelectMod(mMods[selected]);
        }

        // Puts an asterisk beside every listed mod that has pending changes.
        private void UpdateMarks()
        {
            Dictionary<ModDef, bool> changed = mMenuEdits.ChangedMods();
            for (int index = 0; index < mChangeMarkers.Count; index++)
                mChangeMarkers[index].Caption = changed.ContainsKey(mMods[index]) ? "*" : "";
        }

        private bool IsShown(ModDef mod)
        {
            return mod.Rejected || mod.VisibleIf == null || mod.VisibleIf.Evaluate(ValuesOf(mod));
        }

        private void ShowListMessage(string text)
        {
            mListEmpty.Caption = text ?? "";
            mListEmpty.Visible = text != null;
        }

        private void OnSortClick(WindowBase sender, UIButtonClickEventArgs eventArgs)
        {
            RunAfterEvent(delegate
            {
                McmSelf.SortDescending = !McmSelf.SortDescending;
                UpdateSortButton();
                RememberScroll();
                FillModList();
            });
        }

        private void UpdateSortButton()
        {
            bool descending = McmSelf.SortDescending;
            mSort.Selected = descending;
            mSort.TooltipText = "";
        }

        private int FirstUsable()
        {
            for (int index = 0; index < mMods.Count; index++) if (!mMods[index].Rejected) return index;
            return 0;
        }

        private void OnSearchChange(WindowBase sender, UITextChangeEventArgs eventArgs)
        {
            UpdateSearchHint();
            RememberScroll();
            FillModList();
        }

        private void OnModClicked(ItemGrid sender, ItemGridCellClickEvent clicked)
        {
            ModDef mod = clicked.mTag as ModDef;
            if (mod == null || mod == mMod) return;
            Audio.StartSound("ui_secondary_button");
            RememberScroll();
            mModList.SelectedItem = mMods.IndexOf(mod);
            SelectMod(mod);
        }

        private void HideHeaderControls()
        {
            mTabStrip.Visible = false;
            mTabPrev.Visible = false;
            mTabNext.Visible = false;
            mPageBack.Visible = false;
            mPageTitle.Visible = false;
            mRestore.Visible = false;
        }

        private void SelectMod(ModDef mod)
        {
            mMod = mod;
            mTab = null;
            mTabOffset = 0;
            mPages.Clear();
            ClearRows();
            ClearTabs();
            HideStatus();
            HideHeaderControls();
            ShowHeader(mod);
            if (mod == null) return;
            if (mod.Rejected)
            {
                List<string> lines = new List<string>();
                lines.Add(McmText.Ui("RejectedPlayer", "This mod's settings could not be loaded. Please contact the mod's author."));
                for (int index = 0; index < mod.Errors.Count && index < ShownErrors; index++) lines.Add(mod.Errors[index]);
                mStatus.Area = new Rect(mStatusArea.TopLeft.x, mGridArea.TopLeft.y + 12f, mStatusArea.BottomRight.x, mContentArea.BottomRight.y - 20f);
                ShowStatus(string.Join("\n\n", lines.ToArray()));
                return;
            }
            List<TabDef> tabs = VisibleTabs();
            if (tabs.Count == 0) { ShowStatus(McmText.Ui("EmptyPage", "No settings are available.")); return; }
            string remembered;
            TabDef tab = null;
            if (sLastTab.TryGetValue(mod.Id, out remembered)) tab = mod.FindTab(remembered);
            if (tab == null || !tabs.Contains(tab)) tab = tabs[0];
            mRestore.Visible = HasEditable(mod.AllRows());
            SelectTab(tab);
        }

        // Shows the mod's icon, name, version and description above the settings.
        private void ShowHeader(ModDef mod)
        {
            bool icon = mod != null && !mod.Rejected && ShowIcon(mod.Icon);
            float shift = icon ? mIconArea.Width + IconGap : 0f;
            mModTitle.Area = MoveRight(mTitleArea, shift);
            mModInfo.Area = MoveRight(mInfoArea, shift);
            mModTitle.Caption = mod == null ? "" : NameOf(mod);
            mModInfo.Caption = mod == null || mod.Rejected ? "" : McmText.Get(mod.DescriptionKey, mod.Description);
            string version = mod == null || string.IsNullOrEmpty(mod.Version) ? "" : string.Format(McmText.Ui("VersionFormat", "v{0}"), mod.Version);
            mModVersion.Caption = version;
            mModVersion.Visible = version.Length > 0;
            if (version.Length == 0) return;
            float right = mTitleArea.BottomRight.x - VersionRoom;
            mModTitle.AutoSize(false);
            Rect title = mModTitle.Area;
            float end = Math.Min(title.BottomRight.x, right);
            mModTitle.Area = new Rect(title.TopLeft.x, mTitleArea.TopLeft.y, end, mTitleArea.BottomRight.y);
            mModVersion.Area = new Rect(end + VersionGap, mVersionArea.TopLeft.y, mVersionArea.BottomRight.x, mVersionArea.BottomRight.y);
        }

        private static Rect LowerHeader(Rect area)
        {
            const float offset = 5f;
            return new Rect(area.TopLeft.x, area.TopLeft.y + offset, area.BottomRight.x, area.BottomRight.y + offset);
        }

        private static Rect MoveRight(Rect area, float distance)
        {
            return new Rect(area.TopLeft.x + distance, area.TopLeft.y, area.BottomRight.x, area.BottomRight.y);
        }

        // Loads a declared icon: "type:group:instance" in hex, or the name of a PNG image.
        private bool ShowIcon(string icon)
        {
            mModIcon.Visible = false;
            if (string.IsNullOrEmpty(icon)) return false;
            UIImage image = null;
            Safe.Run(delegate
            {
                string[] parts = icon.Split(':');
                ResourceKey key = parts.Length == 3
                    ? new ResourceKey(Convert.ToUInt64(parts[2], 16), Convert.ToUInt32(parts[0], 16), Convert.ToUInt32(parts[1], 16))
                    : ResourceKey.CreatePNGKey(icon, 0u);
                image = UIManager.LoadUIImage(key);
            });
            ImageDrawable drawable = mModIcon.Drawable as ImageDrawable;
            if (image == null || drawable == null) return false;
            drawable.Image = image;
            mModIcon.Visible = true;
            mModIcon.Invalidate();
            return true;
        }

        private static bool HasEditable(List<SettingDef> rows)
        {
            foreach (SettingDef setting in rows) if (setting.HasValue && !setting.ReadOnly) return true;
            return false;
        }

        private List<TabDef> VisibleTabs()
        {
            List<TabDef> tabs = new List<TabDef>();
            foreach (TabDef tab in mMod.Tabs) if (tab.VisibleIf == null || tab.VisibleIf.Evaluate(ValueOf)) tabs.Add(tab);
            return tabs;
        }

        // Lays out the tabs that fit from the current offset, sized to their text; reveal scrolls the selected tab into view.
        private void BuildTabs(bool reveal)
        {
            ClearTabs();
            List<TabDef> tabs = VisibleTabs();
            bool single = tabs.Count <= 1;
            bool onPage = mPages.Count > 0;
            SetCollapsed(single && !onPage);
            mTabStrip.Visible = !single && !onPage;
            mPageBack.Visible = onPage;
            mPageTitle.Visible = onPage;
            mTabPrev.Visible = false;
            mTabNext.Visible = false;
            if (onPage) mPageTitle.Caption = PageTitle();
            if (single || onPage) return;
            List<float> widths = new List<float>();
            float total = -TabSpacing;
            foreach (TabDef tab in tabs)
            {
                widths.Add(TabWidth(tab));
                total += widths[widths.Count - 1] + TabSpacing;
            }
            float room = mTabStrip.Area.Width;
            int selected = tabs.IndexOf(mTab);
            mTabOffset = Math.Max(0, Math.Min(mTabOffset, tabs.Count - 1));
            if (reveal && selected >= 0)
            {
                if (selected < mTabOffset) mTabOffset = selected;
                while (LastFitting(widths, mTabOffset, room) < selected) mTabOffset++;
            }
            int last = LastFitting(widths, mTabOffset, room);
            bool overflow = total > room;
            mTabPrev.Visible = overflow;
            mTabNext.Visible = overflow;
            mTabPrev.Enabled = mTabOffset > 0;
            mTabNext.Enabled = last < tabs.Count - 1;
            float tabLeft = 0f;
            for (int tabIndex = mTabOffset; tabIndex <= last; tabIndex++)
            {
                TabDef tab = tabs[tabIndex];
                Layout layout = UIManager.LoadLayoutAndAddToWindow(Key(tab == mTab ? Layouts.TabSelected : Layouts.Tab), mTabStrip);
                if (layout == null) continue;
                mTabLayouts.Add(layout);
                Button button = layout.GetWindowByExportID(1) as Button;
                button.Area = new Rect(tabLeft, 2f, tabLeft + widths[tabIndex], 32f);
                tabLeft += widths[tabIndex] + TabSpacing;
                mStyle.ApplyTab(button);
                button.Caption = McmText.TabName(tab);
                button.Selected = tab == mTab;
                UIEventHandler<UIButtonClickEventArgs> handler = delegate(WindowBase sender, UIButtonClickEventArgs eventArgs)
                {
                    if (tab == mTab && mPages.Count == 0) { button.Selected = true; return; }
                    RunAfterEvent(delegate
                    {
                        RememberScroll();
                        SelectTab(tab);
                    });
                };
                button.Click += handler;
                mTabCleanup.Add(delegate { button.Click -= handler; });
            }
        }

        private static int LastFitting(List<float> widths, int first, float room)
        {
            float usedWidth = 0f;
            int last = first;
            for (int index = first; index < widths.Count; index++)
            {
                if (index > first && usedWidth + widths[index] > room) break;
                usedWidth += widths[index] + TabSpacing;
                last = index;
            }
            return last;
        }

        // Sizes a tab to its localized name, measured with the page title's font.
        private float TabWidth(TabDef tab)
        {
            Rect area = mPageTitle.Area;
            mPageTitle.Caption = McmText.TabName(tab);
            mPageTitle.AutoSize(false);
            float width = mPageTitle.Area.Width;
            mPageTitle.Area = area;
            return Math.Max(TabMinWidth, Math.Min(TabMaxWidth, width + TabTextPadding));
        }

        private void SetCollapsed(bool collapsed)
        {
            if (collapsed == mCollapsed) return;
            mCollapsed = collapsed;
            float shift = collapsed ? mContentArea.TopLeft.y - mTabStrip.Area.TopLeft.y : 0f;
            mContent.Area = MoveUp(mContentArea, shift);
            mGridTop = mGridArea.TopLeft.y - shift;
            ResizeGrid();
        }

        // Sizes the settings viewport to whole base rows inside the panel; taller rows scroll within it.
        private void ResizeGrid()
        {
            if (mGridTop == 0f) mGridTop = mGridArea.TopLeft.y;
            uint rows = (uint)Math.Max(1, (int)((mContentArea.BottomRight.y - 8f - mGridTop) / UiIds.RowHeight));
            mSettings.CellArea = new Vector2(UiIds.RowWidth, UiIds.RowHeight);
            mSettings.Area = new Rect(mGridArea.TopLeft.x, mGridTop, mGridArea.BottomRight.x, mGridTop + rows * UiIds.RowHeight);
            mSettings.VisibleRows = rows;
        }

        // Adds a row at its own height, which the native grid keeps per row.
        private void AddRow(Window row, object tag, float height)
        {
            if (mRows != null) mRows.DefaultRowHeight = height;
            mSettings.AddItem(new ItemGridCellItem(row, tag));
            if (mRows != null) mRows.DefaultRowHeight = UiIds.RowHeight;
        }

        private static Rect MoveUp(Rect area, float shift)
        {
            return new Rect(area.TopLeft.x, area.TopLeft.y - shift, area.BottomRight.x, area.BottomRight.y);
        }

        private string PageTitle()
        {
            List<string> parts = new List<string>();
            parts.Add(McmText.TabName(mTab));
            foreach (SettingDef page in mPages) parts.Add(McmText.Name(page));
            return string.Join(" / ", parts.ToArray());
        }

        private void ClearTabs()
        {
            RunAll(mTabCleanup);
            Shutdown(mTabLayouts);
        }

        private void OnTabPrevClick(WindowBase sender, UIButtonClickEventArgs eventArgs)
        {
            RunAfterEvent(delegate
            {
                if (mMod == null || mTabOffset == 0) return;
                mTabOffset--;
                BuildTabs(false);
            });
        }

        private void OnTabNextClick(WindowBase sender, UIButtonClickEventArgs eventArgs)
        {
            RunAfterEvent(delegate
            {
                if (mMod == null || !mTabNext.Enabled) return;
                mTabOffset++;
                BuildTabs(false);
            });
        }

        private void SelectTab(TabDef tab)
        {
            mTab = tab;
            mPages.Clear();
            sLastTab[tab.Mod.Id] = tab.Id;
            BuildTabs(true);
            FillRows(true);
        }

        private void OpenPage(SettingDef page)
        {
            RememberScroll();
            mPages.Add(page);
            BuildTabs(true);
            FillRows(true);
        }

        private void OnBackClick(WindowBase sender, UIButtonClickEventArgs eventArgs)
        {
            RunAfterEvent(delegate
            {
                if (mPages.Count == 0) return;
                Audio.StartSound("ui_secondary_button");
                RememberScroll();
                mPages.RemoveAt(mPages.Count - 1);
                BuildTabs(true);
                FillRows(true);
            });
        }

        private SettingDef CurrentPage { get { return mPages.Count == 0 ? null : mPages[mPages.Count - 1]; } }

        // Rebuilds the open page after a change, including tabs and the mod list when conditions on them may have changed.
        private void RedrawRows()
        {
            if (mMod == null || mTab == null) return;
            ModDef mod = mMod;
            if (mod.VisibleIf != null) FillModList();
            if (mMod != mod || mTab == null) return;
            List<TabDef> tabs = VisibleTabs();
            if (!tabs.Contains(mTab))
            {
                if (tabs.Count > 0) SelectTab(tabs[0]);
                else { mPages.Clear(); ClearRows(); BuildTabs(false); ShowStatus(McmText.Ui("HiddenPage", "No settings are available with the current choices.")); }
                UpdateMarks();
                return;
            }
            int first = mSettings.GetFirstVisibleItem();
            if (HasTabConditions(mMod)) BuildTabs(false);
            FillRows(false);
            ScrollTo(first);
            UpdateMarks();
        }

        private static bool HasTabConditions(ModDef mod)
        {
            foreach (TabDef tab in mod.Tabs) if (tab.VisibleIf != null) return true;
            return false;
        }

        // Puts the given row at the top of the settings grid when it exists.
        private bool ScrollTo(int first)
        {
            if (first <= 0 || first >= mSettings.Count) return false;
            mSettings.MakeItemVisible(mSettings.Count - 1);
            mSettings.MakeItemVisible(first);
            return true;
        }

        private void FillRows(bool restoreScroll)
        {
            ClearRows();
            HideStatus();
            if (mTab == null) return;
            SettingDef page = CurrentPage;
            if (page != null && page.Kind == SettingKind.List)
            {
                FillListPage(page);
            }
            else
            {
                List<SettingDef> rows = page != null ? page.Children : mTab.Items;
                List<SettingDef> shown = new List<SettingDef>();
                foreach (SettingDef setting in rows) if (setting.VisibleIf == null || setting.VisibleIf.Evaluate(ValueOf)) shown.Add(setting);
                bool descriptions = ShowDescriptions();
                foreach (SettingDef setting in shown)
                {
                    Window row = BuildRow(setting);
                    if (row == null) continue;
                    if (setting.HasValue && !setting.ReadOnly && setting.Scope == SettingScope.Save && !SettingsStore.WorldLoaded
                        && !mMenuEdits.IsCleared(setting) && SettingsStore.Pending(setting) != null && !SettingsStore.IsHeld(setting))
                    {
                        HookQueuedCancel(row, setting);
                        if (setting.Kind == SettingKind.Toggle) HookQueuedCancel(row.GetChildByID(UiIds.RowCheck, true), setting);
                    }
                    AddRow(row, setting, SizeRow(row, setting, descriptions));
                }
                if (shown.Count == 0)
                    ShowStatus(rows.Count == 0 ? McmText.Ui("EmptyPage", "No settings are available.")
                        : McmText.Ui("HiddenPage", "No settings are available with the current choices."));
            }
            if (!restoreScroll) return;
            int first;
            if (mScroll.TryGetValue(ScrollKey(), out first) && ScrollTo(first)) return;
            if (mSettings.Count > 0) mSettings.MakeItemVisible(0);
        }

        // Follows the pending value of MCM's own setting, so the preview ends with Cancel.
        private bool ShowDescriptions()
        {
            SettingDef setting = Registry.FindSetting(McmSelf.ModId, "ShowDescriptions");
            return setting == null || mMenuEdits.Current(setting) != "false";
        }

        private static float Indent(SettingDef setting)
        {
            return setting.Kind == SettingKind.Toggle ? UiIds.ToggleTextInset : UiIds.RowInset;
        }

        private int DescriptionLines(SettingDef setting)
        {
            if (setting.Kind == SettingKind.Label || setting.Kind == SettingKind.Header || setting.Kind == SettingKind.Separator) return 0;
            string text = McmText.Description(setting);
            return text.Length == 0 ? 0 : Lines(text, UiIds.RowWidth - UiIds.RowInset - Indent(setting));
        }

        // Counts the lines a description wraps to, measured with the description font and its padding removed.
        private int Lines(string text, float width)
        {
            int lines;
            string key = width + "\u001f" + text;
            if (mLines.TryGetValue(key, out lines)) return lines;
            if (!mMeasured)
            {
                mMeasured = true;
                float one = Measure("Ag", width), line = Measure("Ag\nAg", width) - one;
                mCanMeasureText = line >= 8f && line <= 30f && one < 60f;
                if (mCanMeasureText)
                {
                    mDescriptionLineHeight = (float)Math.Ceiling(line);
                    mDescriptionPadding = Math.Max(0f, Math.Min(12f, one - line));
                }
            }
            lines = mCanMeasureText
                ? (int)Math.Round((Measure(text, width) - mDescriptionPadding) / mDescriptionLineHeight)
                : (int)Math.Ceiling(text.Length * 5.5f / width);
            return mLines[key] = Math.Max(1, Math.Min(MaxNoteLines, lines));
        }

        private float Measure(string text, float width)
        {
            mMeasureLabel.Area = new Rect(0f, 0f, width, 400f);
            mMeasureLabel.Caption = text;
            mMeasureLabel.AutoSize(true);
            return mMeasureLabel.Area.Height;
        }

        // Places a check box or button description under its label, shows any other description as the row's tooltip, and returns the row's height.
        private float SizeRow(Window row, SettingDef setting, bool descriptions)
        {
            float rowWidth = UiIds.RowWidth;
            bool underLabel = setting.Kind == SettingKind.Toggle || setting.Kind == SettingKind.Button;
            if (!underLabel) ShowTooltip(row, McmText.Description(setting));
            int lines = descriptions && underLabel ? DescriptionLines(setting) : 0;
            float noteTop = UiIds.RowHeight - 6f, noteBottom = noteTop + lines * mDescriptionLineHeight + mDescriptionPadding;
            float rowHeight = setting.Kind == SettingKind.Header ? UiIds.RowHeight + 8f : lines > 0 ? noteBottom + 8f : UiIds.RowHeight;
            row.Area = new Rect(0f, 0f, rowWidth, rowHeight);
            Text note = row.GetChildByID(UiIds.RowNote, true) as Text;
            if (note != null)
            {
                note.Visible = lines > 0;
                note.Caption = lines > 0 ? McmText.Description(setting) : "";
                note.Area = new Rect(Indent(setting), noteTop, rowWidth - UiIds.RowInset, noteBottom);
            }
            Window rule = row.GetChildByID(UiIds.RowRule, true) as Window;
            if (rule == null) return rowHeight;
            if (setting.Kind == SettingKind.Separator) { rule.Area = new Rect(UiIds.RowInset, rowHeight / 2f - 1f, rowWidth - UiIds.RowInset, rowHeight / 2f + 2f); return rowHeight; }
            (row.GetChildByID(UiIds.RowLabel, true) as Text).Area = new Rect(UiIds.RowInset, rowHeight - 28f, rowWidth - UiIds.RowInset, rowHeight - 6f);
            rule.Area = new Rect(UiIds.RowInset, rowHeight - 5f, rowWidth - UiIds.RowInset, rowHeight - 2f);
            return rowHeight;
        }

        private static readonly uint[] TooltipControls = { UiIds.RowSlider, UiIds.RowValue, UiIds.RowCombo, UiIds.RowEdit, UiIds.RowButton };

        private static void ShowTooltip(Window row, string text)
        {
            row.TooltipText = text;
            foreach (uint id in TooltipControls)
            {
                WindowBase control = row.GetChildByID(id, true);
                if (control != null) control.TooltipText = text;
            }
        }

        private string ValueOf(string id)
        {
            return mMod == null ? null : Value(mMod, id);
        }

        private Converter<string, string> ValuesOf(ModDef mod)
        {
            return delegate(string id) { return Value(mod, id); };
        }

        // Reads a condition input: a pending setting value, or a pack:, mod: or check: requirement.
        private string Value(ModDef mod, string id)
        {
            if (id.IndexOf(':') > 0) return Registry.Requirement(mod, id);
            SettingDef setting;
            return mod.Settings.TryGetValue(id, out setting) ? mMenuEdits.Current(setting) : null;
        }

        private string ScrollKey()
        {
            if (mTab == null) return "";
            string key = SettingsStore.MakeKey(mTab.Mod.Id, mTab.Id);
            foreach (SettingDef page in mPages) key += "/" + page.Id;
            return key;
        }

        private void RememberScroll()
        {
            if (mTab == null) return;
            int first = mSettings.GetFirstVisibleItem();
            if (first >= 0) mScroll[ScrollKey()] = first;
        }

        private void ClearRows()
        {
            RunAll(mRowCleanup);
            mSettings.Clear();
            Shutdown(mRowLayouts);
        }

        private static void Shutdown(List<Layout> layouts)
        {
            foreach (Layout layout in layouts)
            {
                layout.Shutdown();
                layout.Dispose();
            }
            layouts.Clear();
        }

        // Runs an action on the next frame, only if this dialog is still the open one.
        private void RunAfterEvent(McmAction action)
        {
            McmBootstrap.RunLater(delegate
            {
                if (!mStopped && sCurrent == this) action();
            });
        }

        private void RequestRedraw()
        {
            if (mRedrawQueued) return;
            mRedrawQueued = true;
            RunAfterEvent(delegate
            {
                mRedrawQueued = false;
                RedrawRows();
            });
        }

        private bool ConditionOk(SettingDef setting)
        {
            Converter<string, string> values = ValuesOf(setting.Mod);
            return (setting.EnabledIf == null || setting.EnabledIf.Evaluate(values))
                && (setting.Tab.EnabledIf == null || setting.Tab.EnabledIf.Evaluate(values))
                && (setting.Mod.EnabledIf == null || setting.Mod.EnabledIf.Evaluate(values));
        }

        // Builds the grid row for one declared setting in its current state.
        private Window BuildRow(SettingDef setting)
        {
            if (setting.Mod.Id == McmSelf.ModId)
            {
                if (setting.Id == "ActiveProfile") return mProfiles.Unavailable
                    ? CaptionRow(Layouts.RowLabel, McmText.Ui("UnavailableProfiles", "Your profiles could not be read."))
                    : ProfilePicker(setting);
            }
            bool conditionOk = ConditionOk(setting);
            bool enabled = !setting.ReadOnly && conditionOk && (!setting.HasValue || (Registry.CanStore(setting) && mMenuEdits.Readable(setting)));
            if (setting.HasValue && setting.ReadOnly && setting.Kind != SettingKind.Toggle) return ValueRow(setting);
            switch (setting.Kind)
            {
                case SettingKind.Toggle: return ToggleRow(setting, enabled);
                case SettingKind.Slider: return SliderRow(setting, enabled);
                case SettingKind.Integer:
                case SettingKind.Decimal:
                case SettingKind.Text: return TextRow(setting, enabled);
                case SettingKind.Dropdown: return ChoiceRow(setting, enabled);
                case SettingKind.List: return LinkRow(setting, ListSummary(setting), McmText.Ui("EditList", "Edit..."), enabled);
                case SettingKind.Page: return LinkRow(setting, "", McmText.Ui("OpenPage", "Open"), conditionOk);
                case SettingKind.Button: return ActionRow(setting, conditionOk);
                case SettingKind.Header: return CaptionRow(Layouts.RowHeader, McmText.Name(setting));
                case SettingKind.Label: return CaptionRow(Layouts.RowLabel, McmText.Name(setting));
                case SettingKind.Separator: return LoadExport(Layouts.RowRule);
            }
            return null;
        }

        private Window CaptionRow(string layout, string caption)
        {
            Window row = LoadExport(layout);
            (row.GetChildByID(UiIds.RowLabel, true) as Text).Caption = caption;
            return row;
        }

        private Window ToggleRow(SettingDef setting, bool enabled)
        {
            Window row = LoadExport(Layouts.RowToggle);
            Button check = row.GetChildByID(UiIds.RowCheck, true) as Button;
            check.Caption = McmText.Name(setting);
            check.Selected = mMenuEdits.Current(setting) == "true";
            check.Enabled = enabled;
            mStyle.ApplyCheck(check);
            ConfigurePendingAction(row, setting, enabled);
            UIEventHandler<UIButtonClickEventArgs> handler = delegate(WindowBase sender, UIButtonClickEventArgs eventArgs)
            {
                EditValue(setting, check.Selected ? "true" : "false");
            };
            check.Click += handler;
            mRowCleanup.Add(delegate { check.Click -= handler; });
            return row;
        }

        // Lets a right-click stage removal of a queued value, which Cancel leaves untouched.
        private void HookQueuedCancel(WindowBase target, SettingDef setting)
        {
            UIEventHandler<UIMouseEventArgs> cancel = delegate(WindowBase sender, UIMouseEventArgs eventArgs)
            {
                if (eventArgs.MouseKey != MouseKeys.kMouseRight || mStopped || mBusy || SettingsStore.WorldLoaded
                    || mMenuEdits.IsCleared(setting) || SettingsStore.Pending(setting) == null || SettingsStore.IsHeld(setting)) return;
                eventArgs.Handled = true;
                mManualEdits = true;
                mMenuEdits.ClearPending(setting);
                mInvalidEntries.Remove(setting.Key);
                RequestRedraw();
            };
            target.MouseUp += cancel;
            mRowCleanup.Add(delegate { target.MouseUp -= cancel; });
        }

        private bool HasPendingAction(SettingDef setting, bool enabled)
        {
            return enabled && setting.Scope == SettingScope.Save && !SettingsStore.WorldLoaded
                && SettingsStore.Pending(setting) != null && SettingsStore.IsHeld(setting) && !mMenuEdits.IsCleared(setting);
        }

        private void ConfigurePendingAction(Window row, SettingDef setting, bool enabled)
        {
            Button button = (row.GetChildByID(UiIds.RowPending, true) ?? row.GetChildByID(UiIds.RowButton, true)) as Button;
            button.Visible = HasPendingAction(setting, enabled);
            if (!button.Visible) return;
            button.Caption = McmText.Ui("ManagePending", "Review");
            UIEventHandler<UIButtonClickEventArgs> handler = delegate(WindowBase sender, UIButtonClickEventArgs eventArgs)
            {
                Audio.StartSound("ui_secondary_button");
                mManualEdits = true;
                if (TwoButtonDialog.Show(McmText.Ui("RetryQuestion", "Use this setting in the next game you load?"),
                    McmText.Ui("RetryPending", "Use Setting"), McmText.Ui("DiscardPending", "Discard")))
                    mMenuEdits.RetryPending(setting);
                else mMenuEdits.ClearPending(setting);
                mInvalidEntries.Remove(setting.Key);
                RequestRedraw();
            };
            button.Click += handler;
            mRowCleanup.Add(delegate { button.Click -= handler; });
        }

        private void SetRowCaption(Window row, SettingDef setting, bool enabled)
        {
            Text label = row.GetChildByID(UiIds.RowLabel, true) as Text;
            string units = McmText.Units(setting);
            bool field = setting.Kind == SettingKind.Integer || setting.Kind == SettingKind.Decimal;
            label.Caption = McmText.Name(setting) + (field && !string.IsNullOrEmpty(units) ? " (" + units + ")" : "");
            if (!enabled) Dim(label);
        }

        private static void Dim(Text text)
        {
            text.TextColor = new Color((text.TextColor.ARGB & 0x00FFFFFFu) | DimAlpha);
        }

        private Window SliderRow(SettingDef setting, bool enabled)
        {
            Window row = LoadExport(Layouts.RowSlider);
            SetRowCaption(row, setting, enabled);
            Slider slider = row.GetChildByID(UiIds.RowSlider, true) as Slider;
            Text value = row.GetChildByID(UiIds.RowValue, true) as Text;
            int positions = ValueCodec.Positions(setting);
            string shown = mMenuEdits.Current(setting);
            double current;
            ValueCodec.TryDouble(shown, out current);
            slider.MinValue = 0;
            slider.MaxValue = positions;
            slider.Value = current >= setting.Max - 1e-9 ? positions : Math.Max(0, Math.Min(positions, (int)Math.Round((current - setting.Min) / setting.Step)));
            slider.Enabled = enabled;
            ConfigurePendingAction(row, setting, enabled);
            value.Caption = DisplayNumber(setting, shown);
            UIEventHandler<UIValueChangedEventArgs> moved = delegate(WindowBase sender, UIValueChangedEventArgs eventArgs)
            {
                string text = ValueCodec.Format(Math.Min(setting.Max, setting.Min + eventArgs.NewValue * setting.Step));
                if (EditWithoutRedraw(setting, text)) value.Caption = DisplayNumber(setting, mMenuEdits.Current(setting));
            };
            UIEventHandler<UIMouseEventArgs> released = delegate(WindowBase sender, UIMouseEventArgs eventArgs) { FinishEdit(setting, shown); };
            UIEventHandler<UIFocusChangeEventArgs> left = delegate(WindowBase sender, UIFocusChangeEventArgs eventArgs) { FinishEdit(setting, shown); };
            slider.SliderValueChange += moved;
            slider.MouseUp += released;
            slider.FocusLost += left;
            mRowCleanup.Add(delegate { slider.SliderValueChange -= moved; slider.MouseUp -= released; slider.FocusLost -= left; });
            return row;
        }

        // Applies an immediate setting and refreshes dependent rows once a field or slider is finished with, if its value changed.
        private void FinishEdit(SettingDef setting, string shown)
        {
            if (mMenuEdits.Current(setting) != shown) AfterEdit(setting);
        }

        // Formats a number for display: as a percentage when declared, with its localized units.
        private static string DisplayNumber(SettingDef setting, string cleanValue)
        {
            double number;
            string text = cleanValue;
            if (setting.Percent && ValueCodec.TryDouble(cleanValue, out number)) text = ValueCodec.Format(Math.Round(number * 100.0, Math.Max(0, setting.Decimals - 2))) + "%";
            string units = McmText.Units(setting);
            return string.IsNullOrEmpty(units) ? text : text + " " + units;
        }

        private Window TextRow(SettingDef setting, bool enabled)
        {
            Window row = LoadExport(Layouts.RowText);
            SetRowCaption(row, setting, enabled);
            TextEdit edit = row.GetChildByID(UiIds.RowEdit, true) as TextEdit;
            string shown = mMenuEdits.Current(setting);
            edit.MaxTextLength = setting.Kind == SettingKind.Text ? (uint)setting.MaxLength : NumberLength;
            edit.Caption = shown;
            edit.Enabled = enabled;
            edit.ReadOnly = !enabled;
            ConfigurePendingAction(row, setting, enabled);
            UIEventHandler<UITextChangeEventArgs> changed = delegate(WindowBase sender, UITextChangeEventArgs eventArgs) { EditWithoutRedraw(setting, edit.Caption ?? ""); };
            UIEventHandler<UITextEditAcceptEventArgs> accepted = delegate(WindowBase sender, UITextEditAcceptEventArgs eventArgs) { FinishEdit(setting, shown); };
            UIEventHandler<UIFocusChangeEventArgs> left = delegate(WindowBase sender, UIFocusChangeEventArgs eventArgs) { FinishEdit(setting, shown); };
            edit.TextChange += changed;
            edit.TextAccept += accepted;
            edit.FocusLost += left;
            mRowCleanup.Add(delegate { edit.TextChange -= changed; edit.TextAccept -= accepted; edit.FocusLost -= left; });
            return row;
        }

        private Window ChoiceRow(SettingDef setting, bool enabled)
        {
            Window row = LoadExport(Layouts.RowChoice);
            SetRowCaption(row, setting, enabled);
            ComboBox combo = row.GetChildByID(UiIds.RowCombo, true) as ComboBox;
            combo.ValueList.Clear();
            string current = mMenuEdits.Current(setting);
            int selected = 0;
            for (int optionIndex = 0; optionIndex < setting.Options.Count; optionIndex++)
            {
                combo.ValueList.Add(McmText.Option(setting.Options[optionIndex]), setting.Options[optionIndex].Value);
                if (setting.Options[optionIndex].Value == current) selected = optionIndex;
            }
            combo.CurrentSelection = (uint)selected;
            combo.VisibleValuesCount = (uint)Math.Min(setting.Options.Count, UiIds.ComboRows);
            combo.Enabled = enabled;
            ConfigurePendingAction(row, setting, enabled);
            UIEventHandler<UISelectionChangeEventArgs> handler = delegate(WindowBase sender, UISelectionChangeEventArgs eventArgs)
            {
                int index = (int)eventArgs.NewIndex;
                if (index >= 0 && index < setting.Options.Count) EditValue(setting, setting.Options[index].Value);
            };
            combo.SelectionChange += handler;
            mRowCleanup.Add(delegate { combo.SelectionChange -= handler; });
            return row;
        }

        private Window ValueRow(SettingDef setting)
        {
            Window row = LoadExport(Layouts.RowLink);
            SetRowCaption(row, setting, true);
            Text value = row.GetChildByID(UiIds.RowValue, true) as Text;
            Button button = row.GetChildByID(UiIds.RowButton, true) as Button;
            button.Visible = false;
            string text = mMenuEdits.Current(setting);
            if (setting.Kind == SettingKind.Dropdown)
            {
                foreach (OptionDef option in setting.Options) if (option.Value == text) text = McmText.Option(option);
            }
            else if (setting.Kind == SettingKind.List) text = ListSummary(setting);
            value.Caption = setting.Kind == SettingKind.List || setting.Kind == SettingKind.Dropdown || setting.Kind == SettingKind.Text ? text : DisplayNumber(setting, text);
            return row;
        }

        private string ListSummary(SettingDef setting)
        {
            int count = ValueCodec.SplitList(mMenuEdits.Current(setting)).Count;
            return string.Format(McmText.Ui("ListCount", "{0} entries"), count);
        }

        private Window LinkRow(SettingDef setting, string valueText, string buttonText, bool enabled)
        {
            Window row = LoadExport(Layouts.RowLink);
            SetRowCaption(row, setting, enabled);
            Text value = row.GetChildByID(UiIds.RowValue, true) as Text;
            value.Caption = valueText;
            Button button = row.GetChildByID(UiIds.RowButton, true) as Button;
            button.Caption = buttonText;
            button.Enabled = enabled;
            UIEventHandler<UIButtonClickEventArgs> handler = delegate(WindowBase sender, UIButtonClickEventArgs eventArgs)
            {
                Audio.StartSound("ui_secondary_button");
                RunAfterEvent(delegate { OpenPage(setting); });
            };
            button.Click += handler;
            mRowCleanup.Add(delegate { button.Click -= handler; });
            return row;
        }

        // Shows the entries of a List setting with remove, add and queued-change controls.
        private void FillListPage(SettingDef setting)
        {
            bool enabled = !setting.ReadOnly && Registry.CanStore(setting) && mMenuEdits.Readable(setting) && ConditionOk(setting);
            List<string> items = ValueCodec.SplitList(mMenuEdits.Current(setting));
            for (int itemIndex = 0; itemIndex < items.Count; itemIndex++)
            {
                Window row = LoadExport(Layouts.RowListItem);
                (row.GetChildByID(UiIds.RowLabel, true) as Text).Caption = items[itemIndex];
                Button remove = row.GetChildByID(UiIds.RowButton, true) as Button;
                remove.Caption = McmText.Ui("RemoveEntry", "Remove");
                remove.Enabled = enabled;
                int index = itemIndex;
                UIEventHandler<UIButtonClickEventArgs> handler = delegate(WindowBase sender, UIButtonClickEventArgs eventArgs)
                {
                    List<string> now = ValueCodec.SplitList(mMenuEdits.Current(setting));
                    if (index >= now.Count) return;
                    now.RemoveAt(index);
                    EditValue(setting, ValueCodec.JoinList(now));
                };
                remove.Click += handler;
                mRowCleanup.Add(delegate { remove.Click -= handler; });
                AddRow(row, setting, UiIds.RowHeight);
            }
            if (items.Count < setting.MaxItems && enabled)
            {
                Window add = LoadExport(Layouts.RowListAdd);
                TextEdit edit = add.GetChildByID(UiIds.RowEdit, true) as TextEdit;
                Button button = add.GetChildByID(UiIds.RowButton, true) as Button;
                edit.MaxTextLength = (uint)setting.MaxLength;
                button.Caption = McmText.Ui("AddEntry", "Add");
                UIEventHandler<UIButtonClickEventArgs> handler = delegate(WindowBase sender, UIButtonClickEventArgs eventArgs)
                {
                    string entry = (edit.Caption ?? "").Trim();
                    if (entry.Length == 0) return;
                    if (entry.IndexOf(ValueCodec.ListSeparator) >= 0)
                    {
                        Audio.StartSound("ui_error");
                        ShowNotice(McmText.Ui("Title", "Mod Options"), McmText.Ui("ListSeparator", "List entries cannot contain the | character."));
                        return;
                    }
                    List<string> now = ValueCodec.SplitList(mMenuEdits.Current(setting));
                    now.Add(entry);
                    if (!EditValue(setting, ValueCodec.JoinList(now))) Audio.StartSound("ui_error");
                };
                button.Click += handler;
                mRowCleanup.Add(delegate { button.Click -= handler; });
                AddRow(add, setting, UiIds.RowHeight);
            }
            if (HasPendingAction(setting, enabled))
            {
                Window pendingRow = LoadExport(Layouts.RowAction);
                ConfigurePendingAction(pendingRow, setting, enabled);
                AddRow(pendingRow, setting, UiIds.RowHeight);
            }
            if (items.Count == 0 && !enabled) ShowStatus(McmText.Ui("EmptyList", "This list is empty."));
        }

        private Window ActionRow(SettingDef setting, bool conditionOk)
        {
            Window row = LoadExport(Layouts.RowAction);
            Button button = row.GetChildByID(UiIds.RowButton, true) as Button;
            button.Caption = McmText.Name(setting);
            Action<string> action = Registry.ActionFor(setting);
            button.Enabled = action != null && !setting.ReadOnly && conditionOk;
            if (setting.Mod.Id == McmSelf.ModId)
            {
                if (mProfiles.Unavailable || (mProfiles.Active == 0 && (setting.Id == "RenameProfile" || setting.Id == "DeleteProfile")))
                    button.Enabled = false;
                button.Area = new Rect(ProfileLeft, 3f, ProfileRight, 29f);
            }
            UIEventHandler<UIButtonClickEventArgs> handler = delegate(WindowBase sender, UIButtonClickEventArgs eventArgs)
            {
                RunAction(setting);
            };
            button.Click += handler;
            mRowCleanup.Add(delegate { button.Click -= handler; });
            return row;
        }

        private bool EditValue(SettingDef setting, string text)
        {
            if (!EditWithoutRedraw(setting, text)) return false;
            AfterEdit(setting);
            return true;
        }

        private bool EditWithoutRedraw(SettingDef setting, string text)
        {
            string problem;
            mManualEdits = true;
            if (mMenuEdits.EditValue(setting, text, out problem))
            {
                mInvalidEntries.Remove(setting.Key);
                HideStatus();
                return true;
            }
            mInvalidEntries[setting.Key] = McmText.ModName(setting.Mod) + " / " + McmText.Name(setting) + ": " + problem;
            return false;
        }

        private void AfterEdit(SettingDef setting)
        {
            if (mInvalidEntries.ContainsKey(setting.Key)) return;
            if (setting.ApplyImmediately && !mProfiles.Dirty)
            {
                string problems = Problems(mMenuEdits.SaveChanges(setting, mProfiles));
                if (problems != null)
                {
                    Audio.StartSound("ui_error");
                    ShowNotice(McmText.Ui("Title", "Mod Options"), problems);
                }
            }
            RequestRedraw();
        }

        private void OnRestoreClick(WindowBase sender, UIButtonClickEventArgs eventArgs)
        {
            if (mMod == null || mBusy) return;
            ModDef mod = mMod;
            mBusy = true;
            RunAfterEvent(delegate
            {
                try
                {
                    if (!TwoButtonDialog.Show(
                            string.Format(McmText.Ui("RestoreConfirm", "Restore the default settings for {0}?"), McmText.ModName(mod)),
                            McmText.Ui("RestoreAccept", "Accept"), McmText.Ui("RestoreCancel", "Cancel")) || mStopped || mMod != mod) return;
                    mManualEdits = true;
                    List<SettingDef> kept = mMenuEdits.RestoreDefaults(mod);
                    foreach (SettingDef setting in mod.AllRows()) mInvalidEntries.Remove(setting.Key);
                    RedrawRows();
                    if (kept.Count == 0) return;
                    List<string> names = new List<string>();
                    foreach (SettingDef setting in kept) names.Add(McmText.Name(setting));
                    ShowMessage(McmText.Ui("DefaultsKept", "These settings kept their current values because their defaults could not be used:"), names);
                }
                finally { mBusy = false; }
            });
        }

        private void ShowStatus(string text)
        {
            mStatus.Caption = text;
            mStatus.Visible = true;
        }

        private void HideStatus()
        {
            mStatus.Visible = false;
            mStatus.Area = mStatusArea;
        }

        private static ResourceKey Key(string layout)
        {
            return ResourceKey.CreateUILayoutKey(layout, 0u);
        }

        private Window LoadExport(string layout)
        {
            return LoadInto(layout, mRowLayouts);
        }

        private Window LoadInto(string layout, List<Layout> owner)
        {
            Layout loaded = UIManager.LoadLayout(Key(layout));
            if (loaded == null) return null;
            owner.Add(loaded);
            Window window = loaded.GetWindowByExportID(1) as Window;
            mStyle.ApplyText(window, 0);
            return window;
        }

        // Runs a button's action after any confirmation, only while the same dialog, world and declaration are still current.
        private static void RunAction(SettingDef setting)
        {
            McmDialog dialog = sCurrent;
            Action<string> handler = Registry.ActionFor(setting);
            if (sActionRunning || dialog == null || handler == null) return;
            int generation = SettingsStore.Generation;
            sActionRunning = true;
            McmBootstrap.RunLater(delegate
            {
                try
                {
                    if (!Current(dialog, setting, handler, generation)) return;
                    if (setting.Confirm && (!TwoButtonDialog.Show(McmText.Ui("ConfirmAction", "Run this action now?") + "\n\n" + McmText.Name(setting),
                            McmText.Ui("Yes", "Yes"), McmText.Ui("No", "No")) || !Current(dialog, setting, handler, generation))) return;
                    if (Safe.Run(delegate { handler(setting.ActionId); })) Audio.StartSound("ui_secondary_button");
                    else SimpleMessageDialog.Show(McmText.Ui("Title", "Mod Options"), McmText.Ui("ActionFailed", "The action failed:") + "\n" + McmText.Name(setting));
                    RefreshIfOpen();
                }
                finally { sActionRunning = false; }
            });
        }

        private static bool Current(McmDialog dialog, SettingDef setting, Action<string> handler, int generation)
        {
            return sCurrent == dialog && !dialog.mStopped && generation == SettingsStore.Generation
                && Registry.IsCurrent(setting) && Registry.ActionFor(setting) == handler;
        }
    }

    internal sealed class NativeStyle : IDisposable
    {
        private const uint HintAlpha = 0xB3000000u;
        private const uint FillProperty = 0xEEC1B007u;
        private static readonly ulong[] FrameDonors = { 0x54D0A9831E5754E7UL, 0xB73E807A1250DC6FUL, 0xBD8616686C83937BUL };
        private static readonly int[] FrameExports = { 1, 1, 65536 };
        private static readonly PropertyInfo sWindowHandle = typeof(WindowBase).GetProperty("WinHandle",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly MethodInfo sGetDrawable = typeof(UIManager).GetMethod("GetDrawableProperty",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            null, new Type[] { typeof(uint), typeof(uint), typeof(uint) }, null);
        private Layout mLayout;
        private Text mBody, mValue;
        private Button mCheck;
        private Button mTabSample;

        // Styles the dialog with drawables and colors read from the active native UI, so UI replacements carry over.
        internal void Apply(WindowBase dialog, ItemGrid list, Text hint)
        {
            Safe.Run(delegate { ApplyFrame(dialog); });
            Safe.Run(delegate { ApplyButtons(dialog); });
            Safe.Run(delegate
            {
                mLayout = UIManager.LoadLayout(ResourceKey.CreateUILayoutKey("OptionsDialog", 0u));
                WindowBase root = mLayout == null ? null : mLayout.GetWindowByExportID(4097);
                if (root == null) return;
                TabControl graphics = root.GetChildByID(2822726145u, true) as TabControl;
                Window page = root.GetChildByID(0xA83F6210, true) as Window;
                if (page != null)
                {
                    Panel(dialog, page, UiIds.ListBack);
                    Panel(dialog, page, UiIds.ContentPanel);
                }
                Button push = root.GetChildByID(0xA83F6212, true) as Button;
                mTabSample = graphics == null || graphics.Button == null ? push : graphics.Button;
                Button restore = dialog.GetChildByID(UiIds.Restore, true) as Button;
                if (restore != null && push != null) StyleButton(restore, push);
                mBody = root.GetChildByID(0xA83F6218, true) as Text;
                mValue = root.GetChildByID(0xA83F6227, true) as Text;
                mCheck = root.GetChildByID(0xA83F6217, true) as Button;
                ItemGrid grid = root.GetChildByID(0xA83F6299, true) as ItemGrid;
                if (grid != null && list != null)
                {
                    list.GridSelectedBackgroundColor = grid.GridSelectedBackgroundColor;
                    list.GridHighlightedBackgroundColor = grid.GridHighlightedBackgroundColor;
                    list.GridDisabledBackgroundColor = grid.GridDisabledBackgroundColor;
                }
                ApplyText(dialog, 0);
                if (hint != null && mBody != null)
                    hint.TextColor = new Color((mBody.TextColor.ARGB & 0x00FFFFFFu) | HintAlpha);
            });
        }

        private static StdDrawable GetBackground(DrawableBase value)
        {
            MultiDrawable layers = value as MultiDrawable;
            return (layers == null ? value : layers[0]) as StdDrawable;
        }

        // Reads a window's own background drawable, which the public API does not expose.
        private static StdDrawable DialogSurface(WindowBase window)
        {
            if (window == null || sWindowHandle == null || sGetDrawable == null) return null;
            object[] drawableArguments = { sWindowHandle.GetValue(window, null), FillProperty, 0u };
            return GetBackground(sGetDrawable.Invoke(null, drawableArguments) as DrawableBase);
        }

        // Gives the dialog corner the background of the first native dialog that has one.
        private static void ApplyFrame(WindowBase dialog)
        {
            Window shell = dialog.GetChildByID(UiIds.Corner, true) as Window;
            StdDrawable frame = shell == null ? null : GetBackground(shell.Drawable);
            if (frame == null) return;
            ulong[] ids = FrameDonors;
            bool done = false;
            for (int itemIndex = 0; itemIndex < ids.Length && !done; itemIndex++)
            {
                int index = itemIndex;
                Safe.Run(delegate
                {
                    using (Layout layout = UIManager.LoadLayout(new ResourceKey(ids[index], 0x025C95B6, 0)))
                    {
                        if (layout == null) return;
                        done = CopyDrawable(DialogSurface(layout.GetWindowByExportID(FrameExports[index])), frame);
                        layout.Shutdown();
                    }
                });
            }
            if (done) shell.Invalidate();
        }

        private static void ApplyButtons(WindowBase dialog)
        {
            Button accept = dialog.GetChildByID(UiIds.Accept, true) as Button;
            Button cancel = dialog.GetChildByID(UiIds.Cancel, true) as Button;
            if (accept == null || cancel == null) return;
            using (Layout layout = UIManager.LoadLayout(ResourceKey.CreateUILayoutKey("HUDCollectionJournalDialog", 0u)))
            {
                WindowBase journal = layout == null ? null : layout.GetWindowByExportID(1);
                if (journal != null)
                {
                    StdDrawable surface = DialogSurface(journal);
                    foreach (uint id in new uint[] { UiIds.Upper, UiIds.Lower })
                    {
                        Window part = dialog.GetChildByID(id, true) as Window;
                        if (part == null || !CopyDrawable(surface, GetBackground(part.Drawable))) continue;
                        part.ShadeColor = journal.ShadeColor;
                        part.Invalidate();
                    }
                    Button sample = journal.GetChildByID(0x05EF6BD1, true) as Button;
                    if (sample != null) StyleButton(accept, sample);
                }
                if (layout != null) layout.Shutdown();
            }
            StyleButton(cancel, accept);
        }

        private static void StyleButton(Button target, Button sample)
        {
            if (!CopyDrawable(GetBackground(sample.Drawable), GetBackground(target.Drawable))) return;
            if (sample.ShadeColor.Alpha != 0) target.ShadeColor = sample.ShadeColor;
            target.Invalidate();
        }

        private static void Panel(WindowBase dialog, Window page, uint panelId)
        {
            Window panel = dialog.GetChildByID(panelId, true) as Window;
            if (panel == null || !CopyDrawable(GetBackground(page.Drawable), GetBackground(panel.Drawable))) return;
            panel.FillColor = page.FillColor;
            panel.ShadeColor = page.ShadeColor;
            panel.Invalidate();
        }

        // Copies all eight state images and the scaling of a native drawable onto an MCM one.
        private static bool CopyDrawable(StdDrawable source, StdDrawable target)
        {
            if (source == null || target == null || source[DrawableBase.ControlStates.kNormal] == null) return false;
            for (int stateIndex = 0; stateIndex < 8; stateIndex++)
            {
                DrawableBase.ControlStates state = (DrawableBase.ControlStates)stateIndex;
                UIImage image = source[state];
                if (image != null) target[state] = image;
            }
            target.ScaleType = source.ScaleType;
            target.ScaleAmount = source.ScaleAmount;
            target.ScaleArea = source.ScaleArea;
            return true;
        }

        // Copies only the native tab face, since its icon belongs to the donor and MCM supplies the caption.
        internal void ApplyTab(Button tab)
        {
            if (mTabSample == null) return;
            StyleButton(tab, mTabSample);
            StdDrawable face = GetBackground(tab.Drawable);
            if (face == null) return;
            for (int stateIndex = 0; stateIndex < 8; stateIndex++)
            {
                DrawableBase.ControlStates state = (DrawableBase.ControlStates)stateIndex;
                if (face[state] == null) face[state] = face[(DrawableBase.ControlStates)(stateIndex & 4)] ?? face[DrawableBase.ControlStates.kNormal];
            }
            tab.Invalidate();
        }

        internal void ApplyCheck(Button check)
        {
            if (mCheck == null) return;
            check.TextStyle = mCheck.TextStyle;
            CopyDrawable(GetBackground(mCheck.Drawable), GetBackground(check.Drawable));
        }

        internal void ApplyText(WindowBase root, int depth)
        {
            if (mBody == null || root == null || depth > 6) return;
            Text text = root as Text;
            if (text != null && root.ID != UiIds.SearchHint)
                text.TextColor = root.ID == UiIds.RowValue && mValue != null ? mValue.TextColor : mBody.TextColor;
            for (uint childIndex = 0; childIndex < 64; childIndex++)
            {
                WindowBase child = root.GetChildByIndex(childIndex);
                if (child == null) break;
                if (!(child is ItemGrid)) ApplyText(child, depth + 1);
            }
        }

        public void Dispose()
        {
            if (mLayout == null) return;
            mLayout.Shutdown();
            mLayout.Dispose();
            mLayout = null;
            mBody = mValue = null;
            mCheck = null;
        }
    }

    internal static class Layouts
    {
        internal const string Dialog = "ModConfigurationMenu_Dialog_r1";
        internal const string ModCell = "ModConfigurationMenu_ModCell_r1";
        internal const string Tab = "ModConfigurationMenu_Tab_r1";
        internal const string TabSelected = "ModConfigurationMenu_TabSelected_r1";
        internal const string RowToggle = "ModConfigurationMenu_RowToggle_r1";
        internal const string RowSlider = "ModConfigurationMenu_RowSlider_r1";
        internal const string RowChoice = "ModConfigurationMenu_RowChoice_r1";
        internal const string RowText = "ModConfigurationMenu_RowText_r1";
        internal const string RowAction = "ModConfigurationMenu_RowAction_r1";
        internal const string RowHeader = "ModConfigurationMenu_RowHeader_r1";
        internal const string RowLabel = "ModConfigurationMenu_RowLabel_r1";
        internal const string RowRule = "ModConfigurationMenu_RowRule_r1";
        internal const string RowLink = "ModConfigurationMenu_RowLink_r1";
        internal const string RowListItem = "ModConfigurationMenu_RowListItem_r1";
        internal const string RowListAdd = "ModConfigurationMenu_RowListAdd_r1";
    }

    internal static class UiIds
    {
        internal const uint Corner = 0x4D434D1B;
        internal const uint Title = 0x4D434D02;
        internal const uint Search = 0x4D434D04;
        internal const uint ModList = 0x4D434D05;
        internal const uint ModTitle = 0x4D434D06;
        internal const uint TabStrip = 0x4D434D07;
        internal const uint TabPrev = 0x4D434D08;
        internal const uint TabNext = 0x4D434D09;
        internal const uint Settings = 0x4D434D0A;
        internal const uint Status = 0x4D434D0B;
        internal const uint Restore = 0x4D434D0C;
        internal const uint Accept = 0x4D434D0D;
        internal const uint Cancel = 0x4D434D0E;
        internal const uint SearchHint = 0x4D434D0F;
        internal const uint ModInfo = 0x4D434D11;
        internal const uint PageBack = 0x4D434D12;
        internal const uint PageTitle = 0x4D434D13;
        internal const uint Upper = 0x4D434D14;
        internal const uint ContentPanel = 0x4D434D15;
        internal const uint ListBack = 0x4D434D16;
        internal const uint Lower = 0x4D434D17;
        internal const uint Sort = 0x4D434D18;
        internal const int RowHeight = 32;
        internal const int RowWidth = 719;
        internal const int ComboRows = 8;
        internal const float RowInset = 8f;
        internal const float ToggleTextInset = 36f;
        internal const uint RowNote = 0x4D434D2A;
        internal const uint ListEmpty = 0x4D434D19;
        internal const uint RowLabel = 0x4D434D21;
        internal const uint RowCheck = 0x4D434D22;
        internal const uint RowSlider = 0x4D434D23;
        internal const uint RowValue = 0x4D434D24;
        internal const uint RowCombo = 0x4D434D25;
        internal const uint RowEdit = 0x4D434D27;
        internal const uint RowButton = 0x4D434D28;
        internal const uint RowRule = 0x4D434D29;
        internal const uint RowPending = 0x4D434D2B;
        internal const uint RowMark = 0x4D434D2C;
        internal const uint ModIcon = 0x4D434D1C;
        internal const uint ModVersion = 0x4D434D1D;
    }
}
