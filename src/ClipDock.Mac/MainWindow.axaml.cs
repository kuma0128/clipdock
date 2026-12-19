using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClipDock.App;
using ClipDock.Core;

namespace ClipDock.Mac;

public partial class MainWindow : Window
{
    private readonly DownloadLibrary library = new();
    private readonly string historyFile = Path.Combine(AppPaths.Data, "history.dat");
    private readonly string settingsFile = Path.Combine(AppPaths.Data, "settings.json");
    private string outputDirectory = AppPaths.DefaultOutput;
    private Task? installTask;
    private CancellationTokenSource? installCancellation;
    private bool installing;
    // The engine download has been tried at least once since launch; until then a missing engine is about to be fetched.
    private bool engineTried;
    // The launch-time update of an engine that already works: it reports nothing and never asks before closing.
    private bool updatingQuietly;
    // A save waits for that update. It gets a moment to finish, as a new yt-dlp may be what the save needs; the rest is
    // fetched later, from where it stopped.
    private bool updateGivesWay;
    private static readonly TimeSpan UpdateGrace = TimeSpan.FromSeconds(20);
    private bool shuttingDown;
    private bool allowClose;
    private bool loaded;
    private readonly BrowserSession browserSession;
    // Closing the window keeps ClipDock in the menu bar; only the icon's menu or Quit (⌘Q) ends it.
    private readonly MenuBarIcon menuBarIcon;
    private readonly LoginItem loginItem = new();
    private bool startAtLogin = true;
    // The browser tab is a Windows feature; its setting is carried through unchanged.
    private bool browserOverlayEnabled = true;
    // The URL field's text the message under it is about.
    private string? messageText;
    private bool trayNoticeShown;
    private bool exitRequested;
    private bool askingToQuit;
    private bool changingLoginItem;
    private bool statusRead;
    // Launch checks the engine for updates. ClipDock can then wait in the menu bar for days,
    // so it checks again once a day while nothing is being saved, and retries sooner after a failure.
    private static readonly TimeSpan EngineRecheck = TimeSpan.FromHours(24);
    private readonly DispatcherTimer engineTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    private DateTime nextEngineCheck = DateTime.MaxValue;
    // Self-update: checked at launch and once a day, downloaded in the background and verified against the
    // official site's manifest, then installed while ClipDock waits in the menu bar with nothing to save.
    private readonly string updateDirectory = Path.Combine(AppPaths.Data, "updates");
    private readonly string updateMarker = Path.Combine(AppPaths.Data, "update-installing.txt");
    private readonly CancellationTokenSource updateCancellation = new();
    private DateTime nextUpdateCheck = DateTime.MaxValue;
    private bool checkingUpdate;
    private bool updateRequested;
    private bool applyingUpdate;
    // After a failed update ClipDock is opened again as it was. Starting the same update at once would restart it over and
    // over, so for a day only the button does.
    private DateTime automaticUpdateFrom = DateTime.MinValue;
    private UpdateOffer? updateOffer;
    private string? updateFile;

    public MainWindow()
    {
        InitializeComponent();
        ScreenFit.KeepOnScreen(this);
        menuBarIcon = new MenuBarIcon(ShowFromMenuBar, RequestExit);
        VersionLabel.Text = $"ClipDock  {App.Version}  /  {(OperatingSystem.IsMacOS() ? "macOS" : "Avalonia")}";
        HistoryFile.PrepareDataDirectory();
        AppPaths.SweepTemporary();
        JobList.ItemsSource = library.Jobs;
        library.StateChanged += RefreshSummary;
        library.Settled += _ => DownloadSettled();
        LoadState();
        ApplyLoginItemAtLaunch();
        ReportFinishedUpdate();
        RemoveInstalledUpdates();
        foreach (var language in LanguageBox.Items.OfType<ComboBoxItem>())
            if ((string?)language.Tag == Localization.Language) LanguageBox.SelectedItem = language;
        LanguageBox.SelectionChanged += Language_Changed;
        loaded = true;
        browserSession = new BrowserSession(this, SessionStore);
        browserSession.StatusChanged += message => LoginStatus.Text = message;
        OutputLabel.Text = outputDirectory;
        ToolTip.SetTip(OutputLabel, outputDirectory);
        RefreshSummary();
        _ = library.SweepWorkFoldersAsync(outputDirectory);
        UpdateEngineStatus();
        QualityBox.SelectionChanged += (_, _) => SaveState();
        // Choosing one format clears the other, so one handler sees every change.
        Mp3Option.IsCheckedChanged += (_, _) => { UpdateFormat(); SaveState(); };
        UseLoginBox.IsCheckedChanged += (_, _) => SaveState();
        StartAtLoginBox.IsCheckedChanged += StartAtLogin_Changed;
        // Avalonia tells about a change later: the text a message was just shown for is not an edit.
        UrlInput.TextChanged += (_, _) => { if (UrlInput.Text != messageText) ShowUrlMessage(null); };
        UrlInput.PastingFromClipboard += UrlInput_Pasting;
        // Esc closes the settings before any control sees it.
        AddHandler(KeyDownEvent, Window_KeyDown, RoutingStrategies.Tunnel);
        // Not tied to Opened: at login the window stays closed, and the engine is still checked at launch.
        Dispatcher.UIThread.Post(() =>
        {
            if (App.SmokeResultFile is { } result) { _ = RunSmokeAsync(result); return; }
            installTask = InstallEngineAsync();
            _ = CheckForUpdateAsync();
        }, DispatcherPriority.Background);
        // The sign-in session lives in this window, so it is read the first time the window opens.
        Opened += async (_, _) =>
        {
            // Ready to paste a URL as soon as the window is there.
            if (!SettingsLayer.IsVisible) UrlInput.Focus();
            if (statusRead || App.SmokeResultFile is not null) return;
            statusRead = true;
            try { await browserSession.RefreshStatusAsync(); }
            catch (Exception ex) { LoginStatus.Text = ex.Message; }
        };
        engineTimer.Tick += (_, _) =>
        {
            if (DateTime.UtcNow >= nextUpdateCheck) _ = CheckForUpdateAsync();
            RemoveInstalledUpdates();
            TryApplyUpdate(updateRequested);
            if (DateTime.UtcNow < nextEngineCheck || installing || shuttingDown || library.ActiveOperations > 0) return;
            installTask = InstallEngineAsync();
        };
        engineTimer.Start();
        UpdateFormat();
        Closing += OnClosing;
        // The menu bar icon is removed by the lifetime when the process ends.
        Closed += (_, _) => { engineTimer.Stop(); updateCancellation.Cancel(); browserSession.Close(); };
    }

    internal void ShowFromMenuBar()
    {
        if (shuttingDown) return;
        MacApp.ShowInDock(true);
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        MacApp.Activate();
    }
    private async void HideToMenuBar()
    {
        if (!trayNoticeShown && App.SmokeResultFile is null)
        {
            // Said once, the first time the window disappears into the menu bar.
            trayNoticeShown = true;
            SaveState();
            await ConfirmDialog.ShowAsync(this, "ClipDock", Localization.Text("ClipDockはメニューバーで動作しています") + "\n" +
                Localization.Text("ウィンドウを閉じても、保存中の動画はそのまま続きます。メニューバーのClipDockアイコンから、ウィンドウを開いたりClipDockを終了したりできます。"),
                Localization.Text("OK"));
            if (shuttingDown || !IsVisible) return;
        }
        // Hiding would also hide the sign-in window and leave it without an owner; it is opened again from 「ログイン」.
        browserSession.Close();
        Hide();
        MacApp.ShowInDock(false);
        // A downloaded update is installed as soon as the window goes away and nothing is being saved.
        TryApplyUpdate(updateRequested);
    }
    // The menu bar icon's Quit, and macOS's own Quit when there is something to ask about.
    private void RequestExit()
    {
        if (shuttingDown) return;
        // The question is open already: show it again instead of asking twice.
        if (askingToQuit) { ShowFromMenuBar(); return; }
        exitRequested = true;
        // A question about unfinished work is asked over the window, so bring it back first.
        if (installing && !updatingQuietly || library.HasUnfinished) ShowFromMenuBar();
        Close();
    }
    // ⌘Q, Quit in the Dock, or macOS logging out, restarting or shutting down.
    internal void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        if (allowClose) return;
        var hasWork = installing && !updatingQuietly || library.HasUnfinished;
        // Unfinished work is asked about over the window, as from the menu bar (a log out waits for the answer).
        if (shuttingDown || hasWork)
        {
            e.Cancel = true;
            Dispatcher.UIThread.Post(RequestExit);
            return;
        }
        // Nothing to lose: macOS may end ClipDock now, without holding up a log out. The installed engine stays
        // usable when a quiet update is cut short.
        shuttingDown = true;
        engineTimer.Stop();
        installCancellation?.Cancel();
        SaveState();
        allowClose = true;
    }

    private void ApplyLoginItemAtLaunch()
    {
        changingLoginItem = true;
        try
        {
            // Development builds (no app bundle) and --data-dir runs never change the login items.
            if (!OperatingSystem.IsMacOS() || LoginItem.BundleExecutable(Environment.ProcessPath) is not { } executable || AppPaths.UsesCustomDataDirectory)
            { StartAtLoginBox.IsChecked = startAtLogin; return; }
            // A copy opened from the disk image registers nothing; the choice applies once ClipDock runs from Applications.
            if (LoginItem.IsTemporary(executable)) { StartAtLoginBox.IsChecked = false; return; }
            // Keeps the agent pointing at this copy, for example after a move. A choice to turn it off stays off.
            if (startAtLogin) loginItem.Enable(executable);
            StartAtLoginBox.IsChecked = startAtLogin && loginItem.Targets(executable);
            MacApp.RelaunchOnLogin(StartAtLoginBox.IsChecked != true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { StartAtLoginBox.IsChecked = startAtLogin; }
        finally { changingLoginItem = false; }
    }
    private void StartAtLogin_Changed(object? sender, RoutedEventArgs e)
    {
        if (changingLoginItem || shuttingDown) return;
        var enable = StartAtLoginBox.IsChecked == true;
        void Revert(string message)
        {
            changingLoginItem = true;
            StartAtLoginBox.IsChecked = !enable;
            changingLoginItem = false;
            ShowAlert(message);
        }
        try
        {
            if (OperatingSystem.IsMacOS() && LoginItem.BundleExecutable(Environment.ProcessPath) is { } executable && !AppPaths.UsesCustomDataDirectory)
            {
                if (enable && LoginItem.IsTemporary(executable))
                { Revert(Localization.Text("ログイン時に開くには、ClipDockを「アプリケーション」フォルダーに移してから開いてください。")); return; }
                if (enable) loginItem.Enable(executable);
                else loginItem.Disable();
                MacApp.RelaunchOnLogin(!enable);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Revert(Localization.Text("ログイン時の起動設定を変更できませんでした: ") + ex.Message); return; }
        startAtLogin = enable;
        SaveState();
    }

    // Each setting explains itself where it is chosen; a change says nothing more.
    private void Language_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (shuttingDown || LanguageBox.SelectedItem is not ComboBoxItem) return;
        SaveState();
    }
    private string SelectedLanguage => Localization.Normalize((LanguageBox.SelectedItem as ComboBoxItem)?.Tag as string);

    private string Quality => (QualityBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "1080";
    private string Format => Mp3Option.IsChecked == true ? "mp3" : "mp4";
    private bool UseLogin => UseLoginBox.IsChecked == true;
    private void UpdateFormat() => QualityBox.IsEnabled = Format == "mp4";
    // The page from the sign-in window lands in the URL field, ready to be checked and saved.
    private void Login_Click(object? sender, RoutedEventArgs e) => browserSession.Show((UrlInput.Text ?? "").Trim() is { Length: > 0 } url ? url : library.SignInUrl,
        () => library.HasUnfinished, url => { UrlInput.Text = url; Activate(); CloseSettings(); UrlInput.Focus(); });

    // Problems with the URL show under it until the URL is edited; a note (error: false) is shown in gray.
    private void ShowUrlMessage(string? message, bool error = true)
    {
        messageText = message is null ? null : UrlInput.Text;
        UrlMessage.Text = message ?? "";
        UrlMessage.Classes.Set("note", !error);
        UrlMessage.IsVisible = message is not null;
    }
    // Something the user asked for did not work, or ClipDock could not read or save its data. Stays until closed.
    // info: good news worth saying once, such as a finished update.
    private void ShowAlert(string message, bool info = false)
    {
        AlertText.Text = message;
        AlertBar.Classes.Set("info", info);
        AlertBar.IsVisible = true;
    }
    private void CloseAlert_Click(object? sender, RoutedEventArgs e) => AlertBar.IsVisible = false;

    private void StartQueue()
    {
        if (installing) library.ExplainEngineWait();
        if (installing && updatingQuietly && !updateGivesWay && library.HasUnfinished) { updateGivesWay = true; installCancellation?.CancelAfter(UpdateGrace); }
        var tools = ToolInstaller.FindTools();
        if (shuttingDown || installing || !ToolInstaller.IsReady(tools)) return;
        library.Start((item, ct) => DownloadEngine.RunAsync(item, tools, action => Dispatcher.UIThread.Invoke(action), ct,
            (request, token) => Dispatcher.UIThread.InvokeAsync(() => browserSession.CreateCookieFileAsync(request, token))));
        EngineButton.IsEnabled = library.ActiveOperations == 0;
    }

    private void DownloadSettled()
    {
        EngineButton.IsEnabled = !shuttingDown && !installing && library.ActiveOperations == 0;
        if (!shuttingDown) SaveState();
        RefreshSummary();
        TryApplyUpdate(updateRequested);
    }

    private async Task CheckForUpdateAsync()
    {
        if (checkingUpdate || shuttingDown || updateFile is not null || MacUpdater.UpdatableBundle(Environment.ProcessPath) is null) return;
        checkingUpdate = true;
        try
        {
            var offer = await AppUpdate.CheckAsync(updateCancellation.Token);
            if (offer is not null)
            {
                OfferUpdate(offer, await AppUpdate.DownloadAsync(offer, updateDirectory, updateCancellation.Token));
            }
            nextUpdateCheck = DateTime.UtcNow + TimeSpan.FromHours(24);
        }
        // Offline, a moved site, a bad download or a fault in this check itself: keep the current version and try again
        // later. Nothing may end the checks for good, as a failure while setting up the client did in 1.0.5.
        catch (Exception) { nextUpdateCheck = DateTime.UtcNow + TimeSpan.FromHours(1); }
        finally { checkingUpdate = false; }
        TryApplyUpdate(updateRequested);
    }

    // The verified installer is on disk: offer it, now and until it is applied.
    private void OfferUpdate(UpdateOffer offer, string file)
    {
        updateFile = file;
        updateOffer = offer;
        UpdateButton.Content = ClipDock.Core.Localization.Format($"再起動して ClipDock {offer.Version.ToString(3)} に更新");
        ToolTip.SetTip(UpdateButton, ClipDock.Core.Localization.Text("保存中の動画がなく、ClipDockがメニューバーにあるときは自動で更新します。"));
        UpdateButton.IsEnabled = true;
        UpdateButton.IsVisible = true;
    }

    // Hands the verified disk image to the update script and quits; the script reopens ClipDock when it is done.
    private bool TryApplyUpdate(bool userRequested)
    {
        if (updateFile is null || updateOffer is null || applyingUpdate || shuttingDown || installing || checkingUpdate ||
            library.ActiveOperations > 0 || library.HasUnfinished) return false;
        if (!userRequested && (IsVisible || DateTime.UtcNow < automaticUpdateFrom)) return false;
        if (MacUpdater.UpdatableBundle(Environment.ProcessPath) is not { } bundle) return false;
        try
        {
            File.WriteAllText(updateMarker, updateOffer.Version.ToString(3));
            MacUpdater.Start(bundle, updateFile, updateOffer.Version, IsVisible, Path.Combine(AppPaths.Data, "update-install.log"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            try { File.Delete(updateMarker); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            updateFile = null; updateOffer = null; updateRequested = false;
            UpdateButton.IsVisible = false;
            nextUpdateCheck = DateTime.UtcNow + TimeSpan.FromHours(1);
            ShowAlert(ClipDock.Core.Localization.Text("更新を開始できませんでした: ") + ex.Message);
            return false;
        }
        applyingUpdate = true;
        exitRequested = true;
        // Queued: this can run inside the window's own Closing event.
        Dispatcher.UIThread.Post(Close, DispatcherPriority.Background);
        return true;
    }

    private void Update_Click(object? sender, RoutedEventArgs e)
    {
        updateRequested = true;
        if (TryApplyUpdate(true) || updateFile is null) return;
        // Saving goes on; the button says when the update will happen instead.
        UpdateButton.Content = ClipDock.Core.Localization.Text("保存が終わると更新します");
        UpdateButton.IsEnabled = false;
    }

    // After the update script reopened ClipDock: say once that the update is done, or that it will be tried again.
    // The installer or disk image of the running version (and anything older) is deleted; not while a download is written.
    private void RemoveInstalledUpdates()
    {
        if (checkingUpdate) return;
        try { AppUpdate.RemoveInstalled(updateDirectory, AppUpdate.Current); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void ReportFinishedUpdate()
    {
        switch (AppUpdate.TakeOutcome(updateMarker, AppUpdate.Current))
        {
            case UpdateOutcome.Installed:
                ShowAlert(ClipDock.Core.Localization.Format($"ClipDock {AppUpdate.Current.ToString(3)} に更新しました"), info: true);
                break;
            case UpdateOutcome.Failed:
                automaticUpdateFrom = DateTime.UtcNow + TimeSpan.FromHours(24);
                ShowAlert(ClipDock.Core.Localization.Text("前回の更新を完了できませんでした。後でもう一度試します。"));
                break;
        }
    }

    private void Add_Click(object? sender, RoutedEventArgs e) => AddUrl();
    private void UrlInput_KeyDown(object? sender, KeyEventArgs e) { if (e.Key == Key.Enter) { AddUrl(); e.Handled = true; } }
    private void AddUrl()
    {
        if (shuttingDown) { ShowUrlMessage(ClipDock.Core.Localization.Text("終了処理中です。アプリを開き直してから保存してください。")); return; }
        var refused = library.AddAll(UrlInput.Text, new DownloadRequest { Quality = Quality, Format = Format, UseLogin = UseLogin }, outputDirectory, out var problem);
        // What was not added stays in the field, with the reason under it.
        UrlInput.Text = refused;
        ShowUrlMessage(problem);
        SaveState(); RefreshSummary(); StartQueue();
    }

    // The field has one line, which would keep only the first URL of a pasted list.
    private async void UrlInput_Pasting(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        try
        {
            if (Clipboard is { } clipboard && await clipboard.TryGetTextAsync() is { Length: > 0 } text)
                UrlInput.SelectedText = text.Contains('\n') ? string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : text;
        }
        catch (Exception) { /* Another app holds the clipboard: nothing is pasted, as in any text field. */ }
    }

    private static DownloadItem? ItemOf(object? sender) => (sender as Control)?.DataContext as DownloadItem;

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } item) return;
        library.Cancel(item);
        SaveState();
    }
    private void Retry_Click(object? sender, RoutedEventArgs e)
    {
        if (shuttingDown || ItemOf(sender) is not { } item) return;
        if (!library.Retry(item, UseLogin, out var refusal))
        {
            if (refusal is not null) ShowAlert(refusal);
            return;
        }
        SaveState(); RefreshSummary(); StartQueue();
    }
    private void Remove_Click(object? sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } item || !library.Remove(item)) return;
        SaveState(); RefreshSummary();
    }
    private void RefreshSummary()
    {
        CountLabel.Text = library.CompletedCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        menuBarIcon.Text = library.HasUnfinished ? "ClipDock\n" + library.QueueText() : "ClipDock";
        EmptyState.IsVisible = library.Jobs.Count == 0;
    }

    // Settings slide in over the page; Esc, the close button or a click on the dimmed page closes them.
    private void OpenSettings_Click(object? sender, RoutedEventArgs e)
    {
        SettingsLayer.IsVisible = true;
        CloseSettingsButton.Focus();
    }
    private void CloseSettings()
    {
        if (!SettingsLayer.IsVisible) return;
        SettingsLayer.IsVisible = false;
        SettingsButton.Focus();
    }
    private void CloseSettings_Click(object? sender, RoutedEventArgs e) => CloseSettings();
    private void SettingsScrim_PointerPressed(object? sender, PointerPressedEventArgs e) => CloseSettings();
    private void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        // An open language list closes first, as it would anywhere else.
        if (e.Key != Key.Escape || !SettingsLayer.IsVisible || LanguageBox.IsDropDownOpen) return;
        CloseSettings();
        e.Handled = true;
    }
    private async void ChooseOutput_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var start = Directory.Exists(outputDirectory) ? outputDirectory : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = ClipDock.Core.Localization.Text("動画の保存先"), AllowMultiple = false, SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(start)
            });
            if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { Length: > 0 } chosen || !Path.IsPathFullyQualified(chosen)) return;
            outputDirectory = chosen; OutputLabel.Text = outputDirectory; ToolTip.SetTip(OutputLabel, outputDirectory); SaveState();
        }
        catch (Exception ex) { ShowAlert(ClipDock.Core.Localization.Text("保存先を選択できませんでした: ") + ex.Message); }
    }
    private void OpenFolder(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            // The trailing separator makes sure a folder is opened, never a same-named file.
            Shell.Open(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar);
        }
        catch (Exception ex) when (Shell.IsOpenFailure(ex) || ex is ArgumentException or NotSupportedException)
        { ShowAlert(ClipDock.Core.Localization.Text("フォルダーを開けませんでした: ") + ex.Message); }
    }
    private void OpenOutput_Click(object? sender, RoutedEventArgs e) => OpenFolder(outputDirectory);
    private void OpenPage_Click(object? sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } item) return;
        var url = DownloadRequest.IsWebUrl(item.Request.PageUrl) ? item.Request.PageUrl : item.Request.Url;
        if (!DownloadRequest.IsWebUrl(url)) return;
        try { Shell.Open(url); }
        catch (Exception ex) when (Shell.IsOpenFailure(ex)) { ShowAlert(ClipDock.Core.Localization.Text("ページを開けませんでした: ") + ex.Message); }
    }
    private void OpenFile_Click(object? sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } item) return;
        if (!DownloadPlan.IsOutputFile(item.FilePath, item.OutputDirectory, item.Request.Format) || !File.Exists(item.FilePath)) { ShowAlert(ClipDock.Core.Localization.Text("ファイルが見つかりません。移動または削除されていないか確認してください。")); return; }
        try { Shell.Open(item.FilePath); }
        catch (Exception ex) when (Shell.IsOpenFailure(ex)) { ShowAlert(ClipDock.Core.Localization.Text("ファイルを開けませんでした: ") + ex.Message); }
    }
    private void ShowFile_Click(object? sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } item) return;
        if (DownloadPlan.IsOutputFile(item.FilePath, item.OutputDirectory, item.Request.Format) && File.Exists(item.FilePath))
        {
            try { Shell.Reveal(item.FilePath); return; }
            catch (Exception ex) when (Shell.IsOpenFailure(ex)) { }
        }
        OpenFolder(item.OutputDirectory);
    }
    private async void InstallEngine_Click(object? sender, RoutedEventArgs e)
    {
        if (library.ActiveOperations > 0 || installing || shuttingDown) return;
        installTask = InstallEngineAsync();
        await installTask;
    }
    // Never throws: closing the window awaits this task to know the download has really stopped.
    // Runs by itself at launch: the first time it fetches the engine, afterwards it updates it quietly.
    private async Task InstallEngineAsync()
    {
        var quiet = updatingQuietly = ToolInstaller.IsReady(ToolInstaller.FindTools());
        installing = true; updateGivesWay = false; EngineButton.IsEnabled = false;
        if (!quiet)
        {
            SetupText.Text = ClipDock.Core.Localization.Text("初期セットアップ中です。保存エンジンを取得しています…");
            EngineProblem.Text = ClipDock.Core.Localization.Text("保存エンジンを取得できませんでした。通信環境を確認して、もう一度準備してください。");
        }
        UpdateEngineStatus();
        using var cancellation = installCancellation = new CancellationTokenSource();
        // Downloads wait for this task, so a quiet update gives up once the network stops answering.
        var patience = TimeSpan.FromSeconds(45);
        if (quiet) cancellation.CancelAfter(patience);
        var checkedEngine = false;
        try
        {
            var progress = new Progress<string>(message =>
            {
                if (installCancellation != cancellation) return;
                if (quiet) { EngineStatus.Text = message; if (!updateGivesWay) cancellation.CancelAfter(patience); }
                else SetupText.Text = ClipDock.Core.Localization.Text("初期セットアップ中: ") + message;
            });
            // Away from the window's thread: unpacking and copying hundreds of megabytes would freeze it.
            await Task.Run(() => ToolInstaller.InstallAsync(AppPaths.Tools, progress, cancellation.Token));
            checkedEngine = true;
        }
        catch (OperationCanceledException) when (quiet) { }
        catch (OperationCanceledException) { EngineProblem.Text = shuttingDown ? ClipDock.Core.Localization.Text("エンジンの準備を中止しました。") : ClipDock.Core.Localization.Text("エンジンの取得が時間内に終わりませんでした。通信環境を確認して「保存エンジンを準備」を押してください。"); }
        // The installed engine keeps working when an update cannot be fetched.
        catch (Exception) when (quiet) { }
        catch (Exception ex) { EngineProblem.Text = ClipDock.Core.Localization.Text("エンジンの取得に失敗しました: ") + ex.Message; }
        finally
        {
            // At login the network may not be ready yet: a missing engine is retried within minutes, a failed update within half an hour.
            nextEngineCheck = DateTime.UtcNow + (checkedEngine ? EngineRecheck : quiet ? TimeSpan.FromMinutes(30) : TimeSpan.FromMinutes(5));
            installCancellation = null; installing = false; updatingQuietly = false; engineTried = true;
            EngineButton.IsEnabled = !shuttingDown; UpdateEngineStatus(); StartQueue();
            // An update of ClipDock itself waits for this one.
            TryApplyUpdate(updateRequested);
        }
    }
    private void UpdateEngineStatus()
    {
        var ready = ToolInstaller.IsReady(ToolInstaller.FindTools());
        EngineStatus.Text = ready ? ClipDock.Core.Localization.Text("● エンジンの準備完了") : installing ? ClipDock.Core.Localization.Text("○ 初期セットアップ中…") : ClipDock.Core.Localization.Text("○ 保存エンジンを取得できていません");
        // Without an engine nothing can be saved: the first download shows its progress, a failed one its reason and a
        // button to try again. Updates of a working engine run by themselves and show nothing.
        var settingUp = !ready && (installing || !engineTried);
        SetupBanner.IsVisible = settingUp;
        EngineBanner.IsVisible = !ready && !settingUp;
    }

    private static void Select(ComboBox box, string? tag)
    {
        foreach (var item in box.Items.OfType<ComboBoxItem>()) if ((string?)item.Tag == tag) box.SelectedItem = item;
    }

    private void LoadState()
    {
        // Settings and history are read separately, and history entry by entry:
        // one unreadable file or record must not discard everything else.
        try
        {
            if (File.Exists(settingsFile) && JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(settingsFile), Json.Options)?.Upgraded() is { } settings)
            {
                if (settings.OutputDirectory is { Length: > 0 } directory && Path.IsPathFullyQualified(directory)) outputDirectory = directory;
                Select(QualityBox, settings.Quality);
                if (settings.Format == "mp3") Mp3Option.IsChecked = true;
                UseLoginBox.IsChecked = settings.UseLogin;
                browserOverlayEnabled = settings.BrowserOverlayEnabled;
                startAtLogin = settings.StartAtLogin;
                trayNoticeShown = settings.TrayNoticeShown;
            }
        }
        catch (Exception) { AppPaths.SetAside(settingsFile); ShowAlert(ClipDock.Core.Localization.Text("以前の設定を読み込めませんでした。既定の設定で続行します。")); }
        try
        {
            if (!File.Exists(historyFile)) return;
            library.Restore(JsonSerializer.Deserialize<List<SavedDownload?>>(HistoryFile.Read(historyFile), Json.Options) ?? []);
        }
        catch (Exception) { AppPaths.SetAside(historyFile); ShowAlert(ClipDock.Core.Localization.Text("以前の履歴を読み込めませんでした。新しい履歴で続行します。")); }
    }
    private bool SaveState()
    {
        // Restoring the saved selections raises change events before the window is ready.
        if (!loaded) return false;
        try
        {
            HistoryFile.Write(settingsFile, JsonSerializer.SerializeToUtf8Bytes(new AppSettings(outputDirectory, Quality, Format, browserOverlayEnabled, UseLogin, SelectedLanguage, startAtLogin, trayNoticeShown, AppSettings.CurrentVersion), Json.Options), plain: true);
            HistoryFile.Write(historyFile, JsonSerializer.SerializeToUtf8Bytes(library.Snapshot(), Json.Options));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { ShowAlert(ClipDock.Core.Localization.Text("履歴を保存できませんでした: ") + ex.Message); return false; }
    }
    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (allowClose) return;
        // The close button (and ⌘W) hides the window; downloads and the daily engine check go on in the menu bar.
        var exiting = exitRequested || e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown;
        exitRequested = false;
        if (!exiting && !shuttingDown) { e.Cancel = true; HideToMenuBar(); return; }
        // A shutdown started by the lifetime ends the process itself; one started here ends it through App.Quit.
        var quitHere = e.CloseReason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown);
        var hasWork = installing && !updatingQuietly || library.HasUnfinished;
        if (!hasWork && !installing && library.ActiveOperations == 0)
        {
            shuttingDown = true; engineTimer.Stop(); SaveState(); allowClose = true;
            if (quitHere) App.Quit();
            return;
        }
        e.Cancel = true;
        if (shuttingDown || askingToQuit) return;
        // The engine download can take many minutes on a slow line; it is cancellable like any other work.
        var question = installing ? ClipDock.Core.Localization.Text("エンジンの準備を中止して終了しますか？\n終了しない場合、準備はメニューバーで続きます。")
            : ClipDock.Core.Localization.Text("ダウンロードを中断して終了しますか？\n終了しない場合、保存はメニューバーで続きます。");
        if (hasWork)
        {
            askingToQuit = true;
            try { if (!await ConfirmDialog.ShowAsync(this, "ClipDock", question, ClipDock.Core.Localization.Text("終了する"), ClipDock.Core.Localization.Text("続ける"))) return; }
            finally { askingToQuit = false; }
        }
        shuttingDown = true;
        engineTimer.Stop();
        installCancellation?.Cancel();
        var stopDownloads = library.StopAsync();
        try
        {
            if (installTask is not null) await installTask;
            await stopDownloads;
        }
        catch (Exception) { /* The window closes either way; the state below is still saved. */ }
        SaveState(); allowClose = true; Close(); App.Quit();
    }

    // Automated window check (--smoke): proves on a real desktop that the window opens, the sign-in session
    // exists, a page loads in the sign-in window and its address can be read back, and that closing the window
    // keeps ClipDock in the menu bar. Stays open briefly for a screenshot, then quits as the menu bar icon's Quit does.
    private async Task RunSmokeAsync(string resultFile)
    {
        var result = new Dictionary<string, object?> { ["version"] = App.Version, ["language"] = Localization.Language, ["passed"] = false };
        try
        {
            // With --background (the login item) only the menu bar icon is there until its menu opens the window.
            result["background"] = App.StartHidden;
            result["startedHidden"] = !IsVisible;
            result["menuBarIcon"] = menuBarIcon.IsVisible;
            if (App.StartHidden) ShowFromMenuBar();
            await browserSession.WhenReadyAsync().WaitAsync(TimeSpan.FromSeconds(30));
            result["sessionStore"] = SessionStore.AdapterInfo?.ToString();
            result["status"] = await browserSession.RefreshStatusAsync("https://example.com/");
            var loadedPage = new TaskCompletionSource<(string Url, bool Success)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var login = browserSession.Show("https://example.com/", () => false, _ => { });
            login.PageLoaded += (url, success) => loadedPage.TrySetResult((url, success));
            var page = await loadedPage.Task.WaitAsync(TimeSpan.FromSeconds(45));
            result["pageUrl"] = page.Url;
            result["pageLoaded"] = page.Success;
            result["scriptUrl"] = await login.CurrentUrlAsync();
            using var cookies = await browserSession.CreateCookieFileAsync(new DownloadRequest { Url = "https://example.com/" }.Validated(), CancellationToken.None);
            result["cookieFile"] = cookies is not null;
            result["localizedControls"] = ListTitle.Text == Localization.Text("保存したファイル") &&
                login.Title == Localization.Text("ClipDock — サイトにログイン") && SelectedLanguage == Localization.Language;
            // The close button only hides the window (and the sign-in window); the menu bar icon brings it back.
            Close();
            await Task.Delay(TimeSpan.FromSeconds(1));
            result["hidesToMenuBar"] = !IsVisible && !login.IsVisible && !shuttingDown && menuBarIcon.IsVisible;
            ShowFromMenuBar();
            await Task.Delay(TimeSpan.FromSeconds(1));
            result["reopensFromMenuBar"] = IsVisible;
            // The reason a URL was refused stays although completing the URL changed the field's text.
            UrlInput.Text = "www.youtube.com/";
            AddUrl();
            await Task.Delay(500);
            result["refusalStays"] = UrlMessage.IsVisible && UrlInput.Text == "https://www.youtube.com/" && library.Jobs.Count == 0;
            UrlInput.Text = "";
            await Task.Delay(500);
            result["refusalClears"] = !UrlMessage.IsVisible;
            // Only where nobody's clipboard is replaced.
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" && Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync("https://example.com/1\nhttps://example.com/2\n");
                UrlInput.Paste();
                await Task.Delay(1000);
                result["pastesEveryLine"] = UrlInput.Text == "https://example.com/1 https://example.com/2";
                UrlInput.Text = "";
            }
            result["passed"] = page.Success && (string?)result["scriptUrl"] == "https://example.com/" && result["localizedControls"] is true &&
                (bool)result["startedHidden"]! == App.StartHidden && result["menuBarIcon"] is true &&
                result["hidesToMenuBar"] is true && result["reopensFromMenuBar"] is true &&
                result["refusalStays"] is true && result["refusalClears"] is true && result.GetValueOrDefault("pastesEveryLine", true) is true;
        }
        catch (Exception ex) { result["error"] = ex.ToString(); }
        SaveState();
        await File.WriteAllTextAsync(resultFile, JsonSerializer.Serialize(result, Json.Options));
        await Task.Delay(TimeSpan.FromSeconds(12));
        // Nothing is unfinished, so this ends the process without a question; scripts/test-mac.sh waits for that.
        RequestExit();
    }
}
