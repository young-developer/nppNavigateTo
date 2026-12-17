using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Threading;
using Kbg.NppPluginNET.PluginInfrastructure;
using NppPluginNET;
using Control = System.Windows.Forms.Control;
using KeyEventArgs = System.Windows.Forms.KeyEventArgs;
using MouseEventArgs = System.Windows.Forms.MouseEventArgs;
using Path = System.IO.Path;
using Rectangle = System.Drawing.Rectangle;

namespace NavigateTo.Plugin.Namespace
{
    public enum DirectorySearchLevel
    {
        None,
        TopDirOnly,
        TopDirOnlyAndDontAsk,
        RecurseSubdirs,
        RecurseSubdirsAndDontAsk
    }

    partial class FrmNavigateTo : Form
    {
        private readonly IScintillaGateway editor;
        private readonly INotepadPPGateway notepad;
        private const string TABS = "Tabs";
        private const string CMD = "Cmd";
        private const string FOLDER_TOP = "Top Directory";
        private const string FOLDER_SUB = "Sub Directories";
        private const int WM_SETREDRAW = 0x000B;

        public List<FileModel> FileList { get; set; }

        public List<FileModel> FilteredFileList { get; set; }

        public List<string> SelectedFiles { get; set; }

        public string currentDirectory { get; set; }
        public SolidBrush hlBrush { get; set; }

        public string[] filesInCurrentDirectory { get; set; }

        public bool IsFuzzyResult { get; set; }

        public bool shouldReloadFiles { get; set; }

        private Dictionary<string, long> lastReloadTimes { get; set; }

        private Dictionary<string, DirectorySearchLevel> searchLevelOverrides { get; set; }

        private Glob glob { get; set; }

        private DispatcherTimer lastKeyPressTimer;
        internal DispatcherTimer reloadTimer;
        private bool _fileListDirty;
        private long _suppressActivationBufferId = -1;
        private long lastTabEnumerationTicks;


        /// <summary>
        /// function used to filter filenames when not using fuzzy matchin
        /// </summary>
        private Func<string, bool> nonFuzzyFilterFunc;

        ///// <summary>
        ///// does filtering of files in the background
        ///// </summary>
        //private BackgroundWorker backgroundWorker;

        /// <summary>
        /// if there are a lot of files in the current directory, displaying rows for them
        /// could take a VERY LONG TIME, so warn the user.
        /// </summary>
        public int minDirTreeSizeToWarn { get; set; } = 5000;

        private bool tooManyResultsToHighlight { get; set; } = false;

        private List<string> highlightWords = new List<string>();
        private string highlightWordsSource = "";
        private Dictionary<string, Size> highlightWordWidths;
        private Font highlightWidthFont;
        private int highlightWidthMaxWidth = -1;
        private float highlightWidthDpiX = -1f;
        private float highlightWidthDpiY = -1f;

        private bool? lastColumnVisibilityThreshold;
        private float? lastColumnNameWeight;
        private float? lastColumnPathWeight;
        private float? lastColumnSourceWeight;

        public FrmNavigateTo(IScintillaGateway editor, INotepadPPGateway notepad)
        {
            this.editor = editor;
            this.notepad = notepad;
            this.SelectedFiles = new List<string>();
            currentDirectory = null;
            filesInCurrentDirectory = null;
            shouldReloadFiles = true;
            IsFuzzyResult = false;
            lastReloadTimes = new Dictionary<string, long>();
            hlBrush =
                new SolidBrush(
                    Color.FromArgb(FrmSettings.Settings.GetIntSetting(Settings.highlightColorBackground)));
            searchLevelOverrides = new Dictionary<string, DirectorySearchLevel>();
            //backgroundWorker = new BackgroundWorker();
            //backgroundWorker.WorkerSupportsCancellation = true;
            //backgroundWorker.DoWork += BackgroundWorker_DoWork;
            glob = new Glob();
            lastKeyPressTimer = new DispatcherTimer();
            lastKeyPressTimer.Interval = TimeSpan.FromMilliseconds(FrmSettings.Settings.GetIntSetting(Settings.searchDelayMs));
            lastKeyPressTimer.Tick += OnSearchTimerTick;
            reloadTimer = new DispatcherTimer();
            reloadTimer.Interval = TimeSpan.FromMilliseconds(FrmSettings.Settings.GetIntSetting(Settings.reloadDelayMs));
            reloadTimer.Tick += OnReloadTimerTick;
            nonFuzzyFilterFunc = null;
            InitializeComponent();
            // ToolStripDropDown.Show does not block, so the multi-select menu has to
            // hand focus back when it is actually dismissed
            contextMenuStripMultiSelect.Closed += ContextMenuStripMultiSelectClosed;
            // DoubleBuffered is protected on Control; setting it by reflection
            // keeps the flicker fix out of the designer file.
            typeof(Control)
                .GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(dataGridFileList, true);
            LoadSearchHistory();
            ReloadFileList();
            this.notepad.ReloadMenuItems();
            FormStyle.ApplyStyle(this, true, notepad.IsDarkModeEnabled());
            FilterDataGrid("");
        }

        private void LoadSearchHistory()
        {
            try
            {
                string hist = FrmSettings.Settings.GetSetting(Settings.searchHistory);
                if (!string.IsNullOrEmpty(hist))
                {
                    // items are stored as a pipe-separated list
                    var items = hist.Split(new [] {"<|SEP|>"}, StringSplitOptions.RemoveEmptyEntries);
                    // insert in order so most recent is first
                    foreach (var it in items)
                    {
                        if (!searchComboBox.Items.Contains(it))
                            searchComboBox.Items.Add(it);
                    }
                }
            }
            catch(Exception ex)
            {
                MessageBox.Show(ex.ToString(),
                    @"Could not load search history",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        public void SaveSearchHistory()
        {
            try
            {
                // store up to 20 entries to keep INI small
                int max = 20;
                var list = new List<string>();
                foreach (var o in searchComboBox.Items)
                {
                    if (o == null) continue;
                    string s = o.ToString();
                    if (string.IsNullOrWhiteSpace(s)) continue;
                    if (!list.Contains(s)) list.Add(s);
                    if (list.Count >= max) break;
                }
                // serialize as pipe-separated
                string serial = string.Join("<|SEP|>", list);
                FrmSettings.Settings.SetSetting(Settings.searchHistory, serial);
                FrmSettings.Settings.SetIntSetting(Settings.searchHistoryLength, serial.Length);
            }
            catch(Exception ex)
            {
                MessageBox.Show(ex.ToString(),
                    @"Could not save search history",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }


        /// <summary>
        /// reload the list of files that are currently open in Notepad++
        /// </summary>
        public void ReloadFileList()
        {
            if (FileList == null) FileList = new List<FileModel>();
            FileList.Clear();
            int firstViewCount =
                (int)Win32.SendMessage(PluginBase.nppData._nppHandle, (uint)NppMsg.NPPM_GETNBOPENFILES, 0, 1);
            int secondViewCount =
                (int)Win32.SendMessage(PluginBase.nppData._nppHandle, (uint)NppMsg.NPPM_GETNBOPENFILES, 0, 2);

            // NPPM_GETOPENFILENAMES was deprecated in Notepad++ 8.8.2 after being identified as an
            // intermittent 64-bit crash source (https://github.com/notepad-plus-plus/notepad-plus-plus/issues/15997);
            // enumerate documents through the supported buffer-ID messages instead.
            // the message takes no length parameter and writes straight into the buffer;
            // 32768 covers extended-length paths (max 32767 chars + null)
            StringBuilder path = new StringBuilder(32768);
            for (int view = 0; view <= 1; view++)
            {
                int viewCount = view == 0 ? firstViewCount : secondViewCount;
                for (int pos = 0; pos < viewCount; pos++)
                {
                    IntPtr bufferId = Win32.SendMessage(PluginBase.nppData._nppHandle,
                        (uint)NppMsg.NPPM_GETBUFFERIDFROMPOS, pos, view);
                    if (bufferId == IntPtr.Zero)
                        continue;

                    path.Clear();
                    Win32.SendMessage(PluginBase.nppData._nppHandle, (uint)NppMsg.NPPM_GETFULLPATHFROMBUFFERID,
                        bufferId, path);
                    string filePath = path.ToString();

                    bool isPhantomFile = pos == 0
                                           && viewCount == 1
                                           && filePath.Contains("new ");

                    if (!isPhantomFile)
                    {
                        FileList.Add(new FileModel(Path.GetFileName(filePath), filePath, pos,
                            bufferId.ToInt64(), TABS, view));
                    }
                }
            }
            lastTabEnumerationTicks = DateTime.UtcNow.Ticks;
        }

        /// <summary>
        /// use the text of searchComboBox to filter all the things to be searched, which may include:<br></br>
        /// * all files open in NPP<br></br>
        /// * the directory of the currently open file<br></br>
        /// * menu commands
        /// </summary>
        /// <param name="filter"></param>
        public void FilterDataGrid(string filter)
        {
            if (!string.IsNullOrEmpty(searchComboBox.Text))
                filter = searchComboBox.Text;
            bool emptyFilter = string.IsNullOrWhiteSpace(filter);
            if (!emptyFilter)
            {
                glob.Reset();
                nonFuzzyFilterFunc = glob.Parse(filter);
                emptyFilter = glob.globs.Count == 0; // can happen if the user is typing a glob that currently is an invalid regex
            }

            IsFuzzyResult = false;

            foreach (DataGridViewRow selectedRow in dataGridFileList.SelectedRows)
            {
                if (selectedRow.Cells[1].Value != null)
                {
                    SelectedFiles.Add(selectedRow.Cells[1].Value.ToString());
                }
            }

            // Notepad++'s own file-switcher panel pauses painting while it churns
            // rows, then repaints once (WM_SETREDRAW); layout still runs so the
            // Fill-mode columns measure correctly, only WM_PAINT is held back
            Win32.SendMessage(dataGridFileList.Handle, WM_SETREDRAW, 0, 0);
            try
            {
                dataGridFileList.SuspendLayout();
                dataGridFileList.Rows.Clear();
                if (emptyFilter)
                {
                    tooManyResultsToHighlight = FileList.Count >= FrmSettings.Settings.GetIntSetting(Settings.maxResultsHighlightingEnabled);
                    dataGridFileList.Rows.AddRange(FileList.ConvertAll<DataGridViewRow>(file =>
                    {
                        DataGridViewRow newRow = new DataGridViewRow();

                        newRow.CreateCells(dataGridFileList);

                        newRow.Cells[0].Value = file.FileName;
                        newRow.Cells[1].Value = file.FilePath;
                        newRow.Cells[2].Value = file.Source;
                        // close-target disambiguation needs the tab's view/position
                        newRow.Tag = file;
                        return newRow;
                    }).ToArray());
                }
                else
                {
                    //backgroundWorker.CancelAsync(); // cancel the previous filtering
                    //backgroundWorker.RunWorkerAsync(); // filter the file list (run BackgroundWorker_DoWork)
                    FilterEverything(filter);
                    tooManyResultsToHighlight = FilteredFileList.Count >= FrmSettings.Settings.GetIntSetting(Settings.maxResultsHighlightingEnabled);

                    dataGridFileList.Rows.AddRange(FilteredFileList.ConvertAll<DataGridViewRow>(file =>
                    {
                        DataGridViewRow newRow = new DataGridViewRow();

                        newRow.CreateCells(dataGridFileList);

                        newRow.Cells[0].Value = file.FileName;
                        newRow.Cells[1].Value = file.FilePath;
                        newRow.Cells[2].Value = file.Source;
                        // close-target disambiguation needs the tab's view/position
                        newRow.Tag = file;
                        return newRow;
                    }).ToArray());
                }

                highlightWordsSource = searchComboBox.Text.Trim();
                highlightWords = BuildHighlightWords(highlightWordsSource, IsFuzzyResult);

                //auto sort
                if (FrmSettings.Settings.GetIntSetting(Settings.sortAfterFilterBy) != -1)
                {
                    dataGridFileList.Sort(
                        dataGridFileList.Columns[FrmSettings.Settings.GetIntSetting(Settings.sortAfterFilterBy)],
                        FrmSettings.Settings.GetIntSetting(Settings.sortOrderAfterFilterBy) == 0
                            ? ListSortDirection.Ascending
                            : ListSortDirection.Descending);
                }

                //restore selection
                if (SelectedFiles.Count != 0)
                {
                    var selectedSet = new HashSet<string>(SelectedFiles, StringComparer.OrdinalIgnoreCase);
                    foreach (DataGridViewRow row in dataGridFileList.Rows)
                    {
                        row.Selected = selectedSet.Contains(row.Cells[1].Value?.ToString());
                    }
                }

                if (FilteredFileList != null && FilteredFileList.Count != 0 && dataGridFileList.SelectedRows.Count == 0)
                {
                    SelectFirstRow();
                }

                SelectedFiles.Clear();

                dataGridFileList.TopLeftHeaderCell.Value = dataGridFileList.Rows.Count.ToString();
            }
            finally
            {
                dataGridFileList.ResumeLayout(true);
                Win32.SendMessage(dataGridFileList.Handle, WM_SETREDRAW, 1, 0);
                dataGridFileList.Invalidate();
            }
        }

        /// <summary>
        /// filter open files, current directory (if setting on), and menu commands (if setting on)
        /// </summary>
        public void FilterEverything(string filter)//BackgroundWorker_DoWork(object sender, DoWorkEventArgs e)
        {
            searchInTabs(filter, nonFuzzyFilterFunc/*, e*/);

            if (FrmSettings.Settings.GetBoolSetting(Settings.searchInCurrentFolder))
            {
                FilterCurrentDirectory();
            }

            if (FrmSettings.Settings.GetBoolSetting(Settings.searchMenuCommands))
            {
                FilterMenuCommands(nonFuzzyFilterFunc/*, e*/);
            }
        }

       private void searchInTabs(string filter, Func<string, bool> nonFuzzyFilterFunc/*, DoWorkEventArgs e*/)
        {
            //Normal index of search
            if (FrmSettings.Settings.GetBoolSetting(Settings.preferFilenameResults))
            {
                FilteredFileList = FileList
                    .Where(fm => nonFuzzyFilterFunc(fm.FileName))
                    .ToList();

                var existingPaths = new HashSet<string>(FilteredFileList.Select(f => f.FilePath), StringComparer.OrdinalIgnoreCase);
                foreach (var filePath in FileList
                    .Where(fm => nonFuzzyFilterFunc(fm.FilePath)))
                {
                    if (existingPaths.Add(filePath.FilePath))
                    {
                        FilteredFileList.Add(filePath);
                    }
                }
            }
            else
            {
                FilteredFileList = FileList
                    .Where(fm => nonFuzzyFilterFunc(fm.FileName) || nonFuzzyFilterFunc(fm.FilePath))
                    .ToList();
            }
            //run fuzzy search if there are no results from normal search and it is enabled
            bool fuzzy = FrmSettings.Settings.GetBoolSetting(Settings.fuzzySearch);
            if (FilteredFileList != null && FilteredFileList.Count == 0 && fuzzy)
            {
                int fuzzynessTolerance = FrmSettings.Settings.GetIntSetting(Settings.fuzzynessTolerance);
                if (FrmSettings.Settings.GetBoolSetting(Settings.preferFilenameResults))
                {
                    FilteredFileList = SearchUtils.FuzzySearchFilenamePreferred(filter, FileList, fuzzynessTolerance);
                }
                else
                {
                    FilteredFileList = SearchUtils.FuzzySearch(filter, FileList, fuzzynessTolerance);
                }

                IsFuzzyResult = true;
            }
        }

        string[] SearchCurrentDirectory(DirectorySearchLevel searchLevel, long nextTimeToRefresh, string currentDirectory)
        {
            if (searchLevel < DirectorySearchLevel.TopDirOnly)
                return new string[0];
            string[] currentFiles = null;
            if (filesInCurrentDirectory == null ||
                DateTime.UtcNow.Ticks >= nextTimeToRefresh)
            {
                // only load the files in current directory as needed
                var searchOption = searchLevel >= DirectorySearchLevel.RecurseSubdirs
                    ? SearchOption.AllDirectories
                    : SearchOption.TopDirectoryOnly;
                int fileCount = 0;
                string filesInMessage = searchLevel == DirectorySearchLevel.RecurseSubdirs
                    ? "directory tree"
                    : "top directory";
                DirectorySearchLevel newSearchLevel = searchLevel;
                currentFiles = Directory.EnumerateFiles(currentDirectory, "*.*", searchOption)
                    .CheckWhen(
                        x => ++fileCount >= minDirTreeSizeToWarn,
                        () =>
                        {
                            if (searchLevel == DirectorySearchLevel.RecurseSubdirsAndDontAsk ||
                                searchLevel == DirectorySearchLevel.TopDirOnlyAndDontAsk)
                                return false;
                            bool stopIteration = MessageBox.Show($"The {filesInMessage} under this file contains at least {fileCount} files " +
                                $"so it could cause severe latency when searching. Do you still want to search the {filesInMessage}?",
                                $"Very large {filesInMessage}",
                                MessageBoxButtons.YesNo, MessageBoxIcon.Warning
                            ) == DialogResult.No;
                            if (stopIteration)
                            {
                                // drop down to lower search level
                                if (searchLevel == DirectorySearchLevel.RecurseSubdirs)
                                    newSearchLevel = DirectorySearchLevel.TopDirOnly;
                                else
                                    newSearchLevel = DirectorySearchLevel.None;
                            }
                            else
                            {
                                // now that we've checked what the user wants
                                // and the user has confirmed their preferences, we don't need to ask again.
                                if (searchLevel == DirectorySearchLevel.RecurseSubdirs)
                                    newSearchLevel = DirectorySearchLevel.RecurseSubdirsAndDontAsk;
                                else
                                    newSearchLevel = DirectorySearchLevel.TopDirOnlyAndDontAsk;
                            }
                            searchLevelOverrides[currentDirectory] = newSearchLevel;
                            return stopIteration;
                        }
                    )
                    .ToArray();
                shouldReloadFiles = false;
                lastReloadTimes[currentDirectory] = DateTime.UtcNow.Ticks;
                if (newSearchLevel < searchLevel)
                {
                    // the user didn't want to search as many files as their previous option implied
                    if (newSearchLevel == DirectorySearchLevel.TopDirOnly)
                    {
                        return SearchCurrentDirectory(newSearchLevel, nextTimeToRefresh, currentDirectory);
                    }
                    return new string[0];
                }
                return currentFiles;
            }
            // no refresh, just use old files
            return filesInCurrentDirectory ?? new string[0];
        }

        void FilterCurrentDirectory()
        {
            string currentDirectory = notepad.GetCurrentFileDirectory();
            if (string.IsNullOrWhiteSpace(currentDirectory))
                return;
            Func<string, bool> filterFunc = Glob.CacheGlobFuncResultsForTopDirectory(currentDirectory, glob.globFunctions);
            bool userWantsSearchSubdirs = FrmSettings.Settings.GetBoolSetting(Settings.searchInSubDirs);
            DirectorySearchLevel searchLevel = userWantsSearchSubdirs
                ? DirectorySearchLevel.RecurseSubdirs
                : DirectorySearchLevel.TopDirOnly;
            long nextTimeToRefresh = 0;
            if (!shouldReloadFiles &&
                lastReloadTimes.TryGetValue(currentDirectory, out long lastReload))
            {
                long delayBetweenReloads = FrmSettings.Settings.GetIntSetting(Settings.secondsBetweenDirectoryScans) * 10_000_000L; // 10 million ticks per second
                nextTimeToRefresh = lastReload + delayBetweenReloads;
            }
            DirectorySearchLevel searchLevelOverride = searchLevel;
            if (searchLevelOverrides.TryGetValue(currentDirectory, out var searchOverride))
                searchLevelOverride = searchOverride;
            if (searchLevelOverride != searchLevel)
            {
                // if the user had previously chosen to do less searching in this directory
                // than the global settings, follow that local override
                if (searchLevel == DirectorySearchLevel.RecurseSubdirs
                    || (searchLevelOverride <= DirectorySearchLevel.TopDirOnlyAndDontAsk))
                {
                    searchLevel = searchLevelOverride;
                }
            }
            filesInCurrentDirectory = SearchCurrentDirectory(searchLevel, nextTimeToRefresh, currentDirectory);
            var existingPaths = new HashSet<string>(FilteredFileList.Select(f => f.FilePath), StringComparer.OrdinalIgnoreCase);
            string[] dirFiles = filesInCurrentDirectory;
            IEnumerable<string> matchedDirFiles = dirFiles.Length > 10_000
                ? dirFiles.AsParallel().Where(filterFunc)
                : dirFiles.Where(filterFunc);
            foreach (var filePath in matchedDirFiles.ToList())
            {
                if (existingPaths.Add(filePath))
                {
                    FilteredFileList.Add(new FileModel(Path.GetFileName(filePath), filePath, -1, -1,
                        searchLevel >= DirectorySearchLevel.RecurseSubdirs ? FOLDER_SUB : FOLDER_TOP, 0));
                }
            }
        }

        private void FilterMenuCommands(Func<string, bool> filterFunc)
        {
            var existingPaths = new HashSet<string>(FilteredFileList.Select(f => f.FilePath), StringComparer.OrdinalIgnoreCase);
            foreach (var nppMenuCmd in notepad.MainMenuItems
                .Where(e => filterFunc(e.Value))
                .ToList())
            {
                var path = nppMenuCmd.Value;
                if (existingPaths.Add(path))
                {
                    FilteredFileList.Add(new FileModel(
                        nppMenuCmd.Key.ToString(),
                        path, nppMenuCmd.GetHashCode(), (uint)nppMenuCmd.Key,
                        CMD, 0));
                }
            }
        }

        private void RefreshDataGridStyles()
        {
            System.Windows.Forms.DataGridViewCellStyle dataGridViewCellStyle1 =
                new System.Windows.Forms.DataGridViewCellStyle();
            dataGridViewCellStyle1.ForeColor = FrmSettings.Settings.GetColorSetting(Settings.gridTextColor);
            dataGridViewCellStyle1.BackColor = FrmSettings.Settings.GetColorSetting(Settings.rowBackgroundColor);
            dataGridViewCellStyle1.SelectionBackColor =
                FrmSettings.Settings.GetColorSetting(Settings.gridSelectedRowBackground);
            dataGridViewCellStyle1.SelectionForeColor =
                FrmSettings.Settings.GetColorSetting(Settings.gridSelectedRowForeground);
            dataGridFileList.DefaultCellStyle = dataGridViewCellStyle1;
            dataGridFileList.BackgroundColor = FrmSettings.Settings.GetColorSetting(Settings.gridBackgroundColor);
            dataGridFileList.BackColor = FrmSettings.Settings.GetColorSetting(Settings.rowBackgroundColor);
        }

        void frmNavigateAll_VisibleChanged(object sender, EventArgs e)
        {
            // NPP raises this for NPP-initiated show/hide (dock tab switch),
            // so re-sync the plugin's flag with real visibility here
            if (Visible)
            {
                Main.panelShown = true;
                hlBrush.Dispose();
                hlBrush = new SolidBrush(
                    Color.FromArgb(FrmSettings.Settings.GetIntSetting(Settings.highlightColorBackground)));
                SetColumnsWidth();
                RefreshDataGridStyles();
            }
            else
            {
                if (FrmSettings.Settings.GetBoolSetting(Settings.clearOnClose))
                {
                    searchComboBox.Text = "";
                }

                Main.panelShown = false;
                Win32.SendMessage(PluginBase.nppData._nppHandle, (uint)NppMsg.NPPM_SETMENUITEMCHECK,
                    PluginBase._funcItems.Items[Main.idFormNavigateAll]._cmdID, 0);
                hlBrush.Dispose();
            }
        }

        private void SetColumnsWidth()
        {
            float nameWeight = FrmSettings.Settings.GetIntSetting(Settings.columnNameWidth);
            float pathWeight = FrmSettings.Settings.GetIntSetting(Settings.columnPathWidth);
            float sourceWeight = FrmSettings.Settings.GetIntSetting(Settings.columnSourceWidth);
            if (lastColumnNameWeight != nameWeight)
            {
                dataGridFileList.Columns[0].FillWeight = nameWeight;
                lastColumnNameWeight = nameWeight;
            }
            if (lastColumnPathWeight != pathWeight)
            {
                dataGridFileList.Columns[1].FillWeight = pathWeight;
                lastColumnPathWeight = pathWeight;
            }
            if (lastColumnSourceWeight != sourceWeight)
            {
                dataGridFileList.Columns[2].FillWeight = sourceWeight;
                lastColumnSourceWeight = sourceWeight;
            }
        }

        private void frmNavigateAll_Load(object sender, EventArgs e)
        {
        }

        private void dataGridView1_MouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right)
            {
                int currentMouseOverRow = dataGridFileList.HitTest(e.X, e.Y).RowIndex;
                // the right button never moves a DataGridView selection on its own, so
                // point the menus at the right-clicked row unless it is already selected
                if (currentMouseOverRow >= 0 && !dataGridFileList.Rows[currentMouseOverRow].Selected)
                {
                    dataGridFileList.MultiSelect = false;
                    dataGridFileList.MultiSelect = true;
                    dataGridFileList.Rows[currentMouseOverRow].Selected = true;
                    dataGridFileList.CurrentCell = dataGridFileList.Rows[currentMouseOverRow].Cells[0];
                }
                if (dataGridFileList.SelectedRows.Count == 1)
                {
                    if (currentMouseOverRow != -1 &&
                        Equals(dataGridFileList.Rows[currentMouseOverRow].Cells[2].Value, TABS))
                    {
                        FileModel file = FileList.Find(f =>
                            f.FilePath.Equals(dataGridFileList.Rows[currentMouseOverRow].Cells[1].Value));
                        // a stale grid row (file closed since the last rebuild) must do nothing
                        if (file != null)
                        {
                            Win32.SendMessage(PluginBase.nppData._nppHandle, (uint)NppMsg.NPPM_TRIGGERTABBARCONTEXTMENU,
                                file.View,
                                (int)file.FileIndex);
                            // the tab menu's TrackPopupMenuEx runs synchronously inside that
                            // SendMessage, so the menu is gone here and only the editor may
                            // still hold the focus
                            if (FrmSettings.Settings.GetBoolSetting(Settings.keepDlgOpen))
                                FocusGridOnSelectedRow();
                        }
                    }
                }
                else if (dataGridFileList.SelectedRows.Count > 1)
                {
                    contextMenuStripMultiSelect.Show(dataGridFileList, new Point(e.X, e.Y));
                }
            }
        }

        private void SearchComboBoxKeyDown(object sender, KeyEventArgs e)
        {
            switch (e.KeyCode)
            {
                case Keys.Back:
                    if (!e.Control)
                        return;
                    // Ctrl+Backspace: delete the word (sequence of non-whitespace, non-punctuation chars)
                    // ending at the current cursor position.
                    var text = searchComboBox.Text;
                    int currentWordEnd = searchComboBox.SelectionStart;
                    int currentWordStart = currentWordEnd - 1;
                    for (; currentWordStart >= 0; currentWordStart--)
                    {
                        char c = text[currentWordStart];
                        if (Char.IsPunctuation(c) || Char.IsWhiteSpace(c))
                            break;
                    }
                    if (currentWordStart < currentWordEnd - 1)
                        currentWordStart++;
                    string textWithoutCurrentWord = currentWordStart > 0 ? text.Substring(0, currentWordStart) : "";
                    textWithoutCurrentWord += currentWordEnd < text.Length ? text.Substring(currentWordEnd) : "";
                    searchComboBox.Text = textWithoutCurrentWord;
                    searchComboBox.SelectionStart = currentWordStart;
                    searchComboBox.SelectionLength = 0;
                    e.SuppressKeyPress = true;
                    e.Handled = true;
                    break;

                case Keys.Down:
                    e.Handled = NavigateGridDown(e.Shift);
                    break;

                case Keys.Up:
                    e.Handled = NavigateGridUp(e.Shift);
                    break;

                case Keys.Tab:
                    Control next = GetNextControl((Control)sender, !e.Shift);
                    while ((next == null) || (!next.TabStop)) next = GetNextControl(next, !e.Shift);
                    next.Focus();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    break;

                case Keys.Enter:
                    ExecuteCurrentAction();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    break;

                case Keys.Escape:
                    HideWindow();
                    editor.GrabFocus();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    break;
            }
        }


        private bool NavigateGridUp(bool isShiftPressed)
        {
            if (dataGridFileList.Rows.Count == 0)
            {
                return true;
            }

            if (dataGridFileList.SelectedRows.Count == 0)
            {
                SelectFirstRow();
                return true;
            }

            int lastSelectedIndex = dataGridFileList.SelectedRows[dataGridFileList.SelectedRows.Count - 1].Index;
            if (dataGridFileList.MultiSelect)
            {
                dataGridFileList.MultiSelect = false;
                dataGridFileList.MultiSelect = true;
            }


            if (dataGridFileList.Rows[lastSelectedIndex].Index > 0)
            {
                dataGridFileList.Rows[lastSelectedIndex - 1].Selected = true;
                dataGridFileList.CurrentCell = dataGridFileList.Rows[lastSelectedIndex - 1].Cells[0];
            }
            else
            {
                dataGridFileList.Rows[dataGridFileList.Rows.Count - 1].Selected = true;
                dataGridFileList.CurrentCell = dataGridFileList.Rows[dataGridFileList.Rows.Count - 1].Cells[0];
            }

            dataGridFileList.FirstDisplayedScrollingRowIndex = dataGridFileList.SelectedRows[0].Index;
            return true;
        }

        private bool NavigateGridDown(bool isShiftPressed)
        {
            if (dataGridFileList.Rows.Count == 0)
            {
                return true;
            }

            if (dataGridFileList.SelectedRows.Count == 0)
            {
                SelectFirstRow();
                return true;
            }

            int lastSelectedIndex = dataGridFileList.SelectedRows[dataGridFileList.SelectedRows.Count - 1].Index;
            if (dataGridFileList.MultiSelect)
            {
                dataGridFileList.MultiSelect = false;
                dataGridFileList.MultiSelect = true;
            }

            if (dataGridFileList.Rows[lastSelectedIndex].Index + 1 < dataGridFileList.Rows.Count)
            {
                dataGridFileList.Rows[lastSelectedIndex + 1].Selected = true;
                dataGridFileList.CurrentCell = dataGridFileList.Rows[lastSelectedIndex + 1].Cells[0];
            }
            else
            {
                SelectFirstRow();
            }

            dataGridFileList.FirstDisplayedScrollingRowIndex = dataGridFileList.SelectedRows[0].Index;
            return true;
        }

        private void SearchComboBoxTextChanged(object sender, EventArgs e)
        {
            lastKeyPressTimer.Stop();
            lastKeyPressTimer.Start();
        }

        private void OnSearchTimerTick(object sender, EventArgs e)
        {
            lastKeyPressTimer.Stop();
            Search(searchComboBox.Text);
        }

        private void OnReloadTimerTick(object sender, EventArgs e)
        {
            reloadTimer.Stop();
            if (Main.isShuttingDown)
                return;
            if (shouldReloadFiles)
            {
                shouldReloadFiles = false;
                currentDirectory = Main.notepad.GetCurrentFileDirectory();
            }
            ReloadFileList();
            // a visible panel must reflect file events right away; only while hidden
            // the rebuild stays deferred to the unconditional GrabFocus/Enter on show
            if (Visible)
            {
                FilterDataGrid("");
                SelectRowForActiveDocument();
                _fileListDirty = false;
            }
            else
            {
                _fileListDirty = true;
            }
        }

        private void FrmNavigateTo_Enter(object sender, EventArgs e)
        {
            if (_fileListDirty)
            {
                FilterDataGrid("");
                _fileListDirty = false;
            }
        }

        public void StopReloadTimer()
        {
            reloadTimer.Stop();
        }

        // the BUFFERACTIVATED handler consumes this once (see NppNavigateTo.cs): a
        // tab activation caused by the panel itself must not trigger a
        // reload+reselect cycle for the document the grid already reflects
        public bool ShouldSkipActivationRefresh(long bufferId)
        {
            if (bufferId != _suppressActivationBufferId)
                return false;
            _suppressActivationBufferId = -1;
            return true;
        }

        // mirrors the official FileSwitcher's activateItem: after an event-driven
        // refresh the selection tracks the active document again, scrolled into view
        private void SelectRowForActiveDocument()
        {
            IntPtr current = Win32.SendMessage(PluginBase.nppData._nppHandle,
                (uint)NppMsg.NPPM_GETCURRENTBUFFERID, 0, 0);
            if (current == IntPtr.Zero)
                return;
            int activeView = (int)Win32.SendMessage(PluginBase.nppData._nppHandle,
                (uint)NppMsg.NPPM_GETCURRENTVIEW, 0, 0);
            FileModel active = FileList.Find(f => TABS.Equals(f.Source) &&
                                                  f.FileBufferId == current.ToInt64() &&
                                                  (activeView < 0 || f.View == activeView));
            if (active == null)
                return;
            foreach (DataGridViewRow row in dataGridFileList.Rows)
            {
                if (string.Equals(row.Cells[1].Value?.ToString(), active.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    dataGridFileList.MultiSelect = false;
                    dataGridFileList.Rows[row.Index].Selected = true;
                    dataGridFileList.CurrentCell = dataGridFileList.Rows[row.Index].Cells[0];
                    dataGridFileList.MultiSelect = true;
                    return;
                }
            }
        }

        private void Search(string text)
        {
            Task.Run(() =>
            {
                lastKeyPressTimer.Dispatcher.Invoke(() =>
                {
                    if (searchComboBox.Text == text)
                    {
                        int textLength = searchComboBox.Text.Length;
                        bool emptyText = string.IsNullOrWhiteSpace(searchComboBox.Text);
                        int minLength = FrmSettings.Settings.GetIntSetting(Settings.minTypeCharLimit);

                        if (emptyText &&
                            DateTime.UtcNow.Ticks - lastTabEnumerationTicks >
                            FrmSettings.Settings.GetIntSetting(Settings.reloadDelayMs) * TimeSpan.TicksPerMillisecond)
                            ReloadFileList();
                        if (textLength > minLength || emptyText)
                        {
                            FilterDataGrid(searchComboBox.Text);
                        }

                        if (FrmSettings.Settings.GetBoolSetting(Settings.selectFirstRowOnFilter))
                        {
                            SelectFirstRow();
                        }
                    }
                });
            });
            
        }

        private void SelectFirstRow()
        {
            if (dataGridFileList.Rows.Count > 0)
            {
                dataGridFileList.MultiSelect = false;
                dataGridFileList.MultiSelect = true;
                dataGridFileList.Rows[0].Selected = true;
                dataGridFileList.CurrentCell = dataGridFileList.Rows[0].Cells[0];
            }
        }

        private void dataGridView1_MouseDoubleClick(object sender, MouseEventArgs e)
        {
            int index = dataGridFileList.HitTest(e.X, e.Y).RowIndex;
            if (index != -1)
            {
                ExecuteCurrentAction();
            }
        }

        private void SwitchToFile(string path, bool isTab = true)
        {
            string fileName = Path.GetFileName(notepad.GetCurrentFilePath());
            searchComboBox.Items.Remove(fileName);
            searchComboBox.Items.Insert(0, fileName);
            string currentSearchString = searchComboBox.Text;
            // save also search string
            if (!String.IsNullOrEmpty(currentSearchString))
            {
                searchComboBox.Items.Remove(currentSearchString);
                searchComboBox.Items.Insert(0, currentSearchString);
            }

            // notifications dispatch inside the synchronous NPPM_SWITCHTOFILE, so the
            // suppression id is consumed by the activation event or reset right after
            FileModel activatedTab = isTab
                ? FileList.Find(f => TABS.Equals(f.Source) &&
                                      string.Equals(f.FilePath, path, StringComparison.OrdinalIgnoreCase))
                : null;
            if (activatedTab != null)
                _suppressActivationBufferId = activatedTab.FileBufferId;
            notepad.SwitchToFile(path, isTab);
            _suppressActivationBufferId = -1;
            bool keepOpen = FrmSettings.Settings.GetBoolSetting(Settings.keepDlgOpen);
            HideWindow(!keepOpen);
            // NPP SetFocus-es the editor synchronously inside the switch
            // (switchEditViewTo grabFocus), so handing focus straight back lands after it
            if (keepOpen)
                FocusSearchBox();
        }

        private void HideWindow(bool disabled = true)
        {
            if (disabled)
            {
                if (FrmSettings.Settings.GetBoolSetting(Settings.clearOnClose))
                {
                    searchComboBox.Text = "";
                }

                Win32.SendMessage(PluginBase.nppData._nppHandle, (uint)NppMsg.NPPM_DMMHIDE, 0, Handle);
                Win32.SendMessage(PluginBase.nppData._nppHandle, (uint)NppMsg.NPPM_SETMENUITEMCHECK,
                    PluginBase._funcItems.Items[0]._cmdID, 0);
                Main.panelShown = false;
            }
        }

        private void ExecuteCurrentAction()
        {
            if (dataGridFileList.Rows.Count == 0 || dataGridFileList.SelectedRows.Count == 0)
            {
                string fname = searchComboBox.Text.Trim('"');
                if (File.Exists(fname))
                {
                    notepad.OpenFile(fname);
                }
                return;
            }
            object rowSource = dataGridFileList.SelectedRows[0].Cells[2].Value;
            if (rowSource.Equals(CMD))
            {
                NppMenuCmd cmd;
                NppMenuCmd.TryParse(dataGridFileList.SelectedRows[0].Cells[0].Value.ToString(), true, out cmd);
                Win32.SendMessage(PluginBase.nppData._nppHandle, (uint)NppMsg.NPPM_MENUCOMMAND, 0, cmd);
            }
            else
            {
                SwitchToFile(dataGridFileList.SelectedRows[0].Cells[1].Value.ToString(), rowSource.Equals(TABS));
            }
        }

        private void dataGridFileList_Resize(object sender, EventArgs e)
        {
            bool minWidthThreshold = dataGridFileList.Width > FrmSettings.Settings.GetIntSetting(Settings.gridMinWidth);
            if (lastColumnVisibilityThreshold == minWidthThreshold)
                return;
            lastColumnVisibilityThreshold = minWidthThreshold;
            dataGridFileList.Columns[1].Visible = minWidthThreshold;
            dataGridFileList.Columns[2].Visible = minWidthThreshold;

            if (minWidthThreshold)
            {
                SetColumnsWidth();
            }
        }

        private void dataGridFileList_CellPainting(object sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.Value == null
                || string.IsNullOrWhiteSpace(searchComboBox.Text)
                || tooManyResultsToHighlight
                || IsFuzzyResult && (e.ColumnIndex != 0)
                )
                return;

            if (e.RowIndex > -1 && e.ColumnIndex > -1)
            {
                String search = searchComboBox.Text.Trim();
                if (string.IsNullOrWhiteSpace(search))
                    return;

                List<string> filterList = highlightWordsSource == search
                    ? highlightWords
                    : BuildHighlightWords(search, IsFuzzyResult);

                if (filterList.Count == 0)
                    return;

                String gridCellValue = e.FormattedValue.ToString();
                List<Rectangle> rectangleList = new List<Rectangle>();
                bool paintedBackground = false;

                foreach (var word in filterList)
                {
                    string trimmedWord = word.Trim();
                    if (string.IsNullOrEmpty(trimmedWord))
                        continue;

                    var startIndexes = gridCellValue.AllIndexesOf(trimmedWord, true);

                    foreach (var startIndexInCellValue in startIndexes)
                    {
                        if (startIndexInCellValue < 0)
                            continue;

                        if (!paintedBackground)
                        {
                            e.Handled = true;
                            e.PaintBackground(e.CellBounds, true);
                            paintedBackground = true;
                        }

                        int indexOfN = gridCellValue.IndexOf("\n", StringComparison.CurrentCultureIgnoreCase);
                        Rectangle hlRect = new Rectangle();
                        hlRect.Y = e.CellBounds.Y + 2;

                        String sBeforeSearchword = gridCellValue.Substring(0, startIndexInCellValue);
                        Size s1 = TextRenderer.MeasureText(e.Graphics, sBeforeSearchword, e.CellStyle.Font,
                            e.CellBounds.Size, TextFormatFlags.TextBoxControl);

                        if (s1.Width > 5)
                        {
                            hlRect.X = e.CellBounds.X + s1.Width - 5;
                        }
                        else
                        {
                            hlRect.X = e.CellBounds.X + 2;
                        }

                        if (indexOfN != -1 && startIndexInCellValue > indexOfN)
                        {
                            int cellRow2Index = startIndexInCellValue - indexOfN;
                            String breakWord = gridCellValue.Substring(indexOfN, cellRow2Index);
                            Size s3 = TextRenderer.MeasureText(e.Graphics, breakWord, e.CellStyle.Font,
                                e.CellBounds.Size, TextFormatFlags.TextBoxControl);
                            hlRect.X = e.CellBounds.X + 2 + s3.Width - 7;
                            hlRect.Y = e.CellBounds.Y + 2;
                        }

                        if (indexOfN == -1)
                        {
                            Size s4 = TextRenderer.MeasureText(e.Graphics, gridCellValue, e.CellStyle.Font,
                                e.CellBounds.Size, TextFormatFlags.TextBoxControl);
                            if (s4.Width < e.CellBounds.Width)
                            {
                                hlRect.Y = e.CellBounds.Y + ((e.CellBounds.Height - s4.Height) / 2);
                            }
                        }

                        Size s2 = MeasureHighlightWord(trimmedWord, e.CellStyle.Font, e.CellBounds.Size, e.Graphics);
                        hlRect.Width = s2.Width - 6;
                        hlRect.Height = s2.Height;

                        if (hlRect.Width > 0 && hlRect.Height > 0)
                        {
                            rectangleList.Add(hlRect);
                        }
                    }
                }

                foreach (var recto in rectangleList)
                {
                    e.Graphics.FillRectangle(hlBrush, recto);
                }

                e.PaintContent(e.CellBounds);
            }
        }

        public void InvalidateHighlightMeasurements()
        {
            highlightWordWidths = null;
        }

        private static List<string> BuildHighlightWords(string search, bool fuzzy)
        {
            if (fuzzy)
                return search.ToCharArray().Select(c => c.ToString())
                    .Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            var words = Regex.Matches(search, "[\\.\\w]+");
            var list = new List<string>();
            foreach (Match match in words)
                list.Add(match.Value);
            return list;
        }

        private Size MeasureHighlightWord(string word, Font font, Size maxSize, Graphics g)
        {
            if (highlightWordWidths == null
                || !ReferenceEquals(highlightWidthFont, font)
                || highlightWidthMaxWidth != maxSize.Width
                || highlightWidthDpiX != g.DpiX
                || highlightWidthDpiY != g.DpiY)
            {
                highlightWordWidths = new Dictionary<string, Size>();
                highlightWidthFont = font;
                highlightWidthMaxWidth = maxSize.Width;
                highlightWidthDpiX = g.DpiX;
                highlightWidthDpiY = g.DpiY;
            }
            if (!highlightWordWidths.TryGetValue(word, out Size width))
            {
                width = TextRenderer.MeasureText(g, word, font, maxSize, TextFormatFlags.TextBoxControl);
                highlightWordWidths[word] = width;
            }
            return width;
        }

        private void dataGridFileList_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyData == Keys.Escape)
            {
                HideWindow();
                editor.GrabFocus();
                e.Handled = true;
                e.SuppressKeyPress = true;
            }

            if (e.KeyData == Keys.Enter)
            {
                ExecuteCurrentAction();
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        }

        private void FrmNavigateAll_KeyDown(object sender, KeyEventArgs e)
        {
            switch (e.KeyCode)
            {
                case Keys.Down:
                    e.Handled = NavigateGridDown((Control.ModifierKeys & Keys.Shift) == Keys.Shift);
                    break;

                case Keys.Up:
                    e.Handled = NavigateGridUp((Control.ModifierKeys & Keys.Shift) == Keys.Shift);
                    break;

                case Keys.Tab:
                    Control next = GetNextControl((Control)sender, !e.Shift);
                    while ((next == null) || (!next.TabStop)) next = GetNextControl(next, !e.Shift);
                    next.Focus();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    break;

                case Keys.Enter:
                    ExecuteCurrentAction();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    break;

                case Keys.Escape:
                    e.SuppressKeyPress = true;
                    HideWindow();
                    editor.GrabFocus();
                    break;
            }
        }

        private void FrmNavigateAll_KeyPress(object sender, KeyPressEventArgs e)
        {
            searchComboBox.Focus();
            Char pressedKey = e.KeyChar;
            if (Char.IsLetter(pressedKey) || Char.IsSeparator(pressedKey) || Char.IsPunctuation(pressedKey) || Char.IsNumber(pressedKey))
            {
                if (searchComboBox.Text.Length == 0)
                {
                    searchComboBox.Text = e.KeyChar.ToString();
                    searchComboBox.Select(1, 1);
                }
                else
                {
                    searchComboBox.Text += e.KeyChar.ToString();
                    searchComboBox.Select(searchComboBox.Text.Length, 1);
                }
                e.Handled = true;
            }
            else
            {
                searchComboBox.Select(searchComboBox.Text.Length, 1);
            }
        }

        public void GrabFocus()
        {
            searchComboBox.Select();
            FilterDataGrid(searchComboBox.Text);
        }

        // focus-only counterpart of GrabFocus: reclaims the caret without the
        // FilterDataGrid rebuild a plain GrabFocus would trigger.
        // WinForms Select() only routes focus inside an already-active form, so
        // escalate to the raw SetFocus NPP itself uses (Window::grabFocus,
        // DockingCont::selectTab) - same thread/input queue, so it always wins.
        private void FocusSearchBox()
        {
            if (!IsHandleCreated || IsDisposed || !searchComboBox.IsHandleCreated || searchComboBox.IsDisposed)
                return;

            searchComboBox.Select();
            if (!searchComboBox.ContainsFocus)
            {
                searchComboBox.Focus();
                if (!searchComboBox.ContainsFocus)
                {
                    this.Activate();
                    Win32.SetFocus(searchComboBox.Handle);
                }
            }

            // one deferred repair for focus stolen by handlers that run after we
            // return (e.g. NPP WM_ACTIVATE re-grabbing the editor)
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed || !IsHandleCreated || !Win32.IsWindowVisible(Handle) ||
                    !searchComboBox.IsHandleCreated || searchComboBox.IsDisposed)
                    return;
                if (!searchComboBox.ContainsFocus)
                    Win32.SetFocus(searchComboBox.Handle);
            }));
        }

        // leaves the caret on the grid at the selected row; typing stays safe because
        // dataGridFileList_KeyPress forwards characters to the search box
        private void FocusGridOnSelectedRow()
        {
            if (dataGridFileList.SelectedRows.Count == 0)
                return;
            dataGridFileList.CurrentCell = dataGridFileList.SelectedRows[0].Cells[0];
            dataGridFileList.Focus();
        }

        private void ContextMenuStripMultiSelectClosed(object sender, EventArgs e)
        {
            if (FrmSettings.Settings.GetBoolSetting(Settings.keepDlgOpen))
                FocusGridOnSelectedRow();
        }

        private void dataGridFileList_KeyPress(object sender, KeyPressEventArgs e)
        {
            searchComboBox.Focus();
            Char pressedKey = e.KeyChar;
            if (Char.IsLetter(pressedKey) || Char.IsSeparator(pressedKey) || Char.IsPunctuation(pressedKey))
            {
                if (searchComboBox.Text.Length == 0)
                {
                    searchComboBox.Text = e.KeyChar.ToString();
                    searchComboBox.Select(1, 1);
                }
                else
                {
                    searchComboBox.Text += e.KeyChar.ToString();
                    searchComboBox.Select(searchComboBox.Text.Length, 1);
                }

                e.Handled = true;
            }
            else
            {
                searchComboBox.Select(searchComboBox.Text.Length, 1);
            }
        }

        private void toolStripMenuItemClose_Click(object sender, EventArgs e)
        {
            // grid rows can be stale (tabs closed elsewhere) and NPP recycles buffer IDs
            // after close, so resolve every selection against a fresh snapshot and
            // re-prove the active buffer right before each IDM_FILE_CLOSE
            var selectedRows = new List<OpenTabInfo>();
            foreach (DataGridViewRow row in dataGridFileList.SelectedRows)
            {
                if (!TABS.Equals(row.Cells[2].Value))
                    continue;
                var model = row.Tag as FileModel;
                selectedRows.Add(new OpenTabInfo
                {
                    Path = row.Cells[1].Value?.ToString(),
                    View = model == null ? -1 : model.View,
                    Index = model == null ? -1 : (int)model.FileIndex,
                });
            }

            var openTabs = BuildOpenTabMap();
            int openTabCount = TotalOpenTabs();
            StringBuilder path = new StringBuilder(32768);
            var targets = CloseTargetResolver.Resolve(selectedRows, openTabs);
            // highest position first within each view, like Notepad++'s own
            // close-all commands: closing a tab shifts the positions below it
            targets.Sort((x, y) => y.View != x.View ? y.View.CompareTo(x.View) : y.Index.CompareTo(x.Index));
            foreach (OpenTabInfo target in targets)
            {
                // fresh position lookup before every close: it proves the buffer
                // still exists and it survives the index shifts caused by earlier closes
                int posAndView = (int)Win32.SendMessage(PluginBase.nppData._nppHandle,
                    (uint)NppMsg.NPPM_GETPOSFROMBUFFERID, target.BufferId, target.View);
                if (posAndView == -1)
                    continue;
                Win32.SendMessage(PluginBase.nppData._nppHandle, (uint)NppMsg.NPPM_ACTIVATEDOC,
                    posAndView >> 30, posAndView & 0x3FFFFFFF);
                IntPtr current = Win32.SendMessage(PluginBase.nppData._nppHandle,
                    (uint)NppMsg.NPPM_GETCURRENTBUFFERID, 0, 0);
                if (current != target.BufferId)
                    continue;

                path.Clear();
                if ((int)Win32.SendMessage(PluginBase.nppData._nppHandle,
                        (uint)NppMsg.NPPM_GETFULLPATHFROMBUFFERID, current, path) == -1 ||
                    !string.Equals(path.ToString(), target.Path, StringComparison.OrdinalIgnoreCase))
                    // buffer IDs are raw pointers reused after free: the current buffer's
                    // name must still match the resolved one ("new N" for untitled tabs)
                    continue;

                Win32.SendMessage(PluginBase.nppData._nppHandle, (uint)NppMsg.NPPM_MENUCOMMAND,
                    0, NppMenuCmd.IDM_FILE_CLOSE);
                // a cancelled save prompt (or a close that otherwise did not happen) leaves
                // the loop's assumptions false: stop instead of touching further rows
                if (TotalOpenTabs() != openTabCount - 1)
                    break;
                openTabCount--;
            }

            ReloadFileList();
            FilterDataGrid("");
        }

        private Dictionary<string, List<OpenTabInfo>> BuildOpenTabMap()
        {
            var map = new Dictionary<string, List<OpenTabInfo>>(StringComparer.OrdinalIgnoreCase);
            int firstViewCount =
                (int)Win32.SendMessage(PluginBase.nppData._nppHandle, (uint)NppMsg.NPPM_GETNBOPENFILES, 0, 1);
            int secondViewCount =
                (int)Win32.SendMessage(PluginBase.nppData._nppHandle, (uint)NppMsg.NPPM_GETNBOPENFILES, 0, 2);
            StringBuilder path = new StringBuilder(32768);
            for (int view = 0; view <= 1; view++)
            {
                int viewCount = view == 0 ? firstViewCount : secondViewCount;
                for (int pos = 0; pos < viewCount; pos++)
                {
                    IntPtr bufferId = Win32.SendMessage(PluginBase.nppData._nppHandle,
                        (uint)NppMsg.NPPM_GETBUFFERIDFROMPOS, pos, view);
                    if (bufferId == IntPtr.Zero)
                        continue;
                    path.Clear();
                    if ((int)Win32.SendMessage(PluginBase.nppData._nppHandle,
                            (uint)NppMsg.NPPM_GETFULLPATHFROMBUFFERID, bufferId, path) == -1)
                        continue;
                    string filePath = path.ToString();
                    if (filePath.Length == 0)
                        continue;
                    // untitled tabs are keyed by their "new N" label; a name can occur
                    // twice (same file cloned into both views), so keep every entry
                    List<OpenTabInfo> entries;
                    if (!map.TryGetValue(filePath, out entries))
                    {
                        entries = new List<OpenTabInfo>();
                        map[filePath] = entries;
                    }
                    entries.Add(new OpenTabInfo
                    {
                        Path = filePath,
                        BufferId = bufferId,
                        View = view,
                        Index = pos
                    });
                }
            }
            return map;
        }

        private int TotalOpenTabs()
        {
            return (int)Win32.SendMessage(PluginBase.nppData._nppHandle, (uint)NppMsg.NPPM_GETNBOPENFILES, 0, 1) +
                   (int)Win32.SendMessage(PluginBase.nppData._nppHandle, (uint)NppMsg.NPPM_GETNBOPENFILES, 0, 2);
        }

        private void dataGridFileList_RowPostPaint(object sender, DataGridViewRowPostPaintEventArgs e)
        {
        }
    }
}