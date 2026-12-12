using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Data;
using Windows.UI.Core;
using Windows.Storage;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Input;
using Windows.Foundation;
using Windows.Devices.Input;
using Windows.System;
using Windows.Graphics.Display;
using Windows.Gaming.Input;
using Windows.Media.Core;
using Windows.UI.ViewManagement;
using Windows.UI.StartScreen;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;
using Windows.Storage.Streams;

namespace GreenVitaUwp
{
    public sealed class CatalogCoverConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            var uri = value as Uri;
            return CatalogCache.Image(uri, (parameter as string) == "Banner" ? 168 : 320);
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language)
        {
            throw new NotSupportedException();
        }
    }

    public sealed partial class MainPage : Page
    {
        private readonly XboxClient client = new XboxClient();
        private DispatcherTimer pollTimer;
        private XcloudRtcClient rtcClient;
        private CloudSession activeSession;
        private bool loginCheckInProgress;
        private bool signedIn;
        private bool settingsReady;
        private bool catalogLoaded;
        private bool playStarting;
        private bool searchOpen;
        private List<GameItem> catalog = new List<GameItem>();
        private GameItem selectedGame;
        private bool openedFromRecentGames;
        private const string RecentGamesSetting = "RecentGameIds";
        private const int RecentGamesLimit = 10;
        private string pendingTileGame;
        private bool pinInProgress;
        private GameItem pendingCoverFocus;
        private uint? edgePointerId;
        private Point edgeStart;
        private bool pressedMenuTab;
        private bool endingStream;
        private bool physicalGamepadConnected;
        private bool touchPadRequested = true;
        private bool enteredFullScreen;
        private DisplayOrientations? previousOrientation;
        private readonly DispatcherTimer streamStatsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private readonly bool logMobilePlayback = Windows.System.Profile.AnalyticsInfo.VersionInfo.DeviceFamily == "Windows.Mobile";
        private MediaStreamSource streamMediaSource;
        private MediaStreamSource observedStatsSource;
        private NativeVideoSession nativeVideo;
        private double nativeVideoAspect;
        private uint lastNativeFrames;
        private NativeVideoSession.Stats nativeStats;
        private int renderedSamples;
        private long lastFpsSample, lastDecodedSample, nextPlaybackLog;
        private bool hasRenderedSamples;
        private ulong? lastDecodedFrames;
        private string lastVideoStatsId;
        private int statsNetworkInFlight = -1;
        private double? statsPing, statsDecodedFps;
        private bool statsFailedLogged;
        private int statsRevision;
        public MainPage()
        {
            InitializeComponent();
            if (XboxClient.HasSavedSession)
            {
                SignInButton.Visibility = Visibility.Collapsed;
                CatalogPlaceholderTitle.Text = Ui.Text("Checking");
                CatalogPlaceholderText.Text = "";
            }
            var values = ApplicationData.Current.LocalSettings.Values;
            SelectSetting(AppLanguageBox, Ui.Preference);
            var locale = values.ContainsKey("locale") ? values["locale"] as string : "";
            for (var i = 0; i < LocaleBox.Items.Count; i++)
                if ((string)((ComboBoxItem)LocaleBox.Items[i]).Tag == locale) { LocaleBox.SelectedIndex = i; break; }
            var savedRegion = values.ContainsKey("serverRegions") ? values["serverRegions"] as string : "";
            for (var i = 0; i < ServerRegionsBox.Items.Count; i++)
                if ((string)((ComboBoxItem)ServerRegionsBox.Items[i]).Tag == savedRegion) { ServerRegionsBox.SelectedIndex = i; break; }
            SelectSetting(ResolutionBox, CloudVideoPreferences.DefaultResolution);
            SelectSetting(FpsBox, "60");
            if (values.ContainsKey("streamResolution")) SelectSetting(ResolutionBox, values["streamResolution"] as string);
            if (values.ContainsKey("streamFps")) SelectSetting(FpsBox, values["streamFps"] as string);
            StreamStatsToggle.IsChecked = values.ContainsKey("streamStatsVisible") && values["streamStatsVisible"] is bool showStats && showStats;
            TouchGamepadSetting.IsOn = values.ContainsKey("touchGamepadEnabled") &&
                values["touchGamepadEnabled"] is bool touchEnabled && touchEnabled;
            TouchPadOverlay.ReadingChanged += (reading, canceledButtons, canceledLeft, canceledRight) =>
                rtcClient?.SetVirtualPadReading(reading, canceledButtons, canceledLeft, canceledRight);
            streamStatsTimer.Tick += StreamStats_Tick;
            ApplySettings();
            settingsReady = true;
            Loaded += MainPage_Loaded;
            Loaded += RegisterBackNavigation;
            Unloaded += UnregisterBackNavigation;
        }

        private async void MainPage_Loaded(object sender, RoutedEventArgs e)
        {
            if (loginCheckInProgress || catalogLoaded) return;
            loginCheckInProgress = true;
            try
            {
                StatusText.Text = XboxClient.HasSavedSession ? Ui.Text("CheckingXbox") : "";
                if (await client.LoadSavedLoginAsync()) await LoadCatalogAsync();
                else
                {
                    StatusText.Text = "";
                    RestoreCatalogAction();
                }
            }
            catch
            {
                StatusText.Text = signedIn ? Ui.Text("CatalogError") : Ui.Text("LoginError");
                RestoreCatalogAction();
            }
            finally
            {
                loginCheckInProgress = false;
            }
        }

        private void Settings_Click(object sender, RoutedEventArgs e)
        {
            if (searchOpen) SetSearchOpen(false);
            SettingsPanel.Visibility = SettingsPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            UpdateBackNavigation();
        }

        private void AppLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (settingsReady && AppLanguageBox.SelectedItem is ComboBoxItem item)
                Ui.Preference = (string)item.Tag;
        }

        private void Locale_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!settingsReady || LocaleBox.SelectedItem == null) return;
            SaveSettings();
            ApplySettings();
        }

        private void ServerRegions_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!settingsReady || ServerRegionsBox == null) return;
            SaveSettings();
            ApplySettings();
        }

        private void VideoSettings_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!settingsReady || !(sender is ComboBox box)) return;
            var tag = SelectedTag(box, null);
            if (tag == null) return;
            var values = ApplicationData.Current.LocalSettings.Values;
            if (box == ResolutionBox) values["streamResolution"] = tag;
            else if (box == FpsBox) values["streamFps"] = tag;
        }

        private void TouchGamepadSetting_Toggled(object sender, RoutedEventArgs e)
        {
            if (!settingsReady) return;
            ApplicationData.Current.LocalSettings.Values["touchGamepadEnabled"] = TouchGamepadSetting.IsOn;
            if (TouchGamepadSetting.IsOn) touchPadRequested = true;
            UpdateTouchPad();
        }

        private void TouchPadMenu_Click(object sender, RoutedEventArgs e)
        {
            touchPadRequested = TouchPadMenuToggle.IsChecked == true;
            UpdateTouchPad();
        }

        private void UpdateTouchPad()
        {
            var enabled = TouchGamepadSetting.IsOn && touchPadRequested;
            var visible = enabled && rtcClient != null && StreamView.Visibility == Visibility.Visible &&
                StreamSidebar.Visibility != Visibility.Visible && !physicalGamepadConnected;
            TouchPadMenuToggle.IsEnabled = TouchGamepadSetting.IsOn;
            TouchPadMenuToggle.IsChecked = enabled;
            var wasVisible = TouchPadOverlay.Visibility == Visibility.Visible;
            if (wasVisible && !visible)
                ResetTouchPad();
            TouchPadOverlay.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            rtcClient?.SetVirtualPadEnabled(enabled);
        }

        private void ResetTouchPad()
        {
            TouchPadOverlay.Reset();
            rtcClient?.ClearVirtualPad();
        }

        private static void SelectSetting(ComboBox box, string tag)
        {
            for (var i = 0; i < box.Items.Count; i++)
            {
                if (!(box.Items[i] is ComboBoxItem item) || (item.Tag as string) != tag) continue;
                box.SelectedIndex = i;
                return;
            }
        }

        private static string SelectedTag(ComboBox box, string fallback)
        {
            return ((box.SelectedItem as ComboBoxItem)?.Tag as string) ?? fallback;
        }

        private void SaveSettings()
        {
            var values = ApplicationData.Current.LocalSettings.Values;
            var localeItem = LocaleBox == null ? null : LocaleBox.SelectedItem as ComboBoxItem;
            var regionItem = ServerRegionsBox == null ? null : ServerRegionsBox.SelectedItem as ComboBoxItem;
            values["locale"] = localeItem == null ? "" : (string)localeItem.Tag;
            values["serverRegions"] = regionItem == null ? "" : (string)regionItem.Tag;
        }

        private void ApplySettings()
        {
            if (client == null || LocaleBox == null || LocaleBox.SelectedItem == null) return;
            var selected = (string)((ComboBoxItem)LocaleBox.SelectedItem).Tag;
            client.Locale = string.IsNullOrEmpty(selected) ? Ui.SystemGameLocale(LocaleBox) : selected;
            var regionItem = ServerRegionsBox == null ? null : ServerRegionsBox.SelectedItem as ComboBoxItem;
            client.ServerRegions = regionItem == null ? "" : (string)regionItem.Tag;
        }

        private async void SignIn_Click(object sender, RoutedEventArgs e)
        {
            SignInButton.IsEnabled = false;
            try
            {
                StatusText.Text = Ui.Text("CheckingXbox");
                if (await client.LoadSavedLoginAsync()) { await LoadCatalogAsync(); return; }
                var code = await client.BeginDeviceCodeAsync();
                CodeText.Text = code.UserCode;
                StatusText.Text = string.Format(Ui.Text("DeviceCode"), code.VerificationUri);
                pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(code.IntervalSeconds) };
                pollTimer.Tick += PollTimer_Tick;
                pollTimer.Start();
            }
            catch (Exception ex) { StatusText.Text = ex.Message; RestoreCatalogAction(); }
        }

        private async void PollTimer_Tick(object sender, object e)
        {
            pollTimer.Stop();
            try
            {
                var authorized = await client.PollDeviceCodeAsync();
                if (authorized) { pollTimer.Tick -= PollTimer_Tick; CodeText.Text = ""; await LoadCatalogAsync(); }
                else if (!client.DeviceCodeExpired) { pollTimer.Interval = TimeSpan.FromSeconds(client.PollIntervalSeconds); pollTimer.Start(); }
                else { CodeText.Text = ""; StatusText.Text = Ui.Text("Expired"); SignInButton.IsEnabled = true; }
            }
            catch (Exception ex) { StatusText.Text = ex.Message; RestoreCatalogAction(); }
        }

        private void RestoreCatalogAction()
        {
            SignInButton.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
            SignInButton.IsEnabled = !signedIn;
            RetryCatalogButton.Visibility = signedIn && !catalogLoaded ? Visibility.Visible : Visibility.Collapsed;
            CatalogPlaceholderTitle.Text = signedIn ? Ui.Text("Unavailable") : Ui.Text("Library");
            CatalogPlaceholderText.Text = signedIn ? Ui.Text("RetryCatalog") : Ui.Text("LoginHint");
        }

        private async void RetryCatalog_Click(object sender, RoutedEventArgs e)
        {
            try { await LoadCatalogAsync(); }
            catch (Exception ex) { StatusText.Text = ex.Message; RestoreCatalogAction(); }
        }

        private async Task LoadCatalogAsync()
        {
            if (pollTimer != null) pollTimer.Stop();
            signedIn = true;
            SignInButton.Visibility = Visibility.Collapsed;
            RetryCatalogButton.Visibility = Visibility.Collapsed;
            CatalogPlaceholderTitle.Text = Ui.Text("Loading");
            CatalogPlaceholderText.Text = "";
            StatusText.Text = Ui.Text("LoadingArt");
            catalog = await client.GetCatalogAsync();
            catalogLoaded = true;
            StatusText.Text = "";
            SearchButton.IsEnabled = catalog.Count > 0;
            SignInButton.Visibility = Visibility.Collapsed;
            ApplyCatalogSearch();
            if (!OpenPendingTileGame() && catalog.Count != 0)
            {
                if (RecentGamesList.Items.Count > 0 && RecentGamesList.Items[0] is GameItem recent)
                    FocusCover(recent, true);
                else
                    FocusCover(catalog[0]);
            }
        }

        private void Search_Click(object sender, RoutedEventArgs e)
        {
            SettingsPanel.Visibility = Visibility.Collapsed;
            SetSearchOpen(!searchOpen);
            if (searchOpen) SearchBox.Focus(FocusState.Pointer);
        }

        private void SetSearchOpen(bool open)
        {
            searchOpen = open;
            SearchBox.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (!open) SearchBox.Text = "";
            UpdateBackNavigation();
        }

        private void Search_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (catalogLoaded) ApplyCatalogSearch();
        }

        private void ApplyCatalogSearch()
        {
            pendingCoverFocus = null;
            var query = SearchBox.Text.Trim();
            RefreshRecentGames(query.Length == 0);
            var results = catalog;
            if (query.Length != 0)
            {
                var comparer = CultureInfo.CurrentCulture.CompareInfo;
                results = catalog.FindAll(game => comparer.IndexOf(game.Title, query,
                    CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0);
            }
            CatalogHeading.Text = query.Length == 0 ? Ui.Text("Cloud") : Ui.Text("Results");
            CatalogCount.Text = results.Count == 1 ? Ui.Text("One") : string.Format(Ui.Text("Many"), results.Count);
            GamesList.ItemsSource = results;
            GamesList.Visibility = results.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            CatalogPlaceholder.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            CatalogPlaceholderTitle.Text = Ui.Text("Empty");
            CatalogPlaceholderText.Text = query.Length == 0
                ? Ui.Text("NoGames")
                : Ui.Text("OtherName");
        }

        private void GamesList_Loaded(object sender, RoutedEventArgs e) => UpdateCatalogColumns(GamesList.ActualWidth);

        private void GamesList_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateCatalogColumns(e.NewSize.Width);

        private void UpdateCatalogColumns(double availableWidth)
        {
            if (availableWidth <= 0 || !(GamesList.ItemsPanelRoot is ItemsWrapGrid panel)) return;
            var width = Math.Max(1, availableWidth - 8);
            var columns = Math.Max(1, Math.Min(8, (int)(width / 124)));
            var cellWidth = Math.Floor(width / columns);
            panel.ItemWidth = cellWidth;
            panel.ItemHeight = Math.Min(312, Math.Round(cellWidth * 1.27 + 53));
        }

        private void GamesList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (!(e.ClickedItem is GameItem game) || playStarting) return;
            var id = TileGameId(game);
            if (!string.IsNullOrWhiteSpace(id))
            {
                var ids = ReadRecentGameIds();
                ids.RemoveAll(value => string.Equals(value, id, StringComparison.OrdinalIgnoreCase));
                ids.Insert(0, id);
                if (ids.Count > RecentGamesLimit) ids.RemoveRange(RecentGamesLimit, ids.Count - RecentGamesLimit);
                ApplicationData.Current.LocalSettings.Values[RecentGamesSetting] = string.Join("\n", ids);
                RefreshRecentGames(SearchBox.Text.Trim().Length == 0);
            }
            OpenGameDetails(game, sender == RecentGamesList);
        }

        private static List<string> ReadRecentGameIds()
        {
            var values = ApplicationData.Current.LocalSettings.Values;
            var saved = values.TryGetValue(RecentGamesSetting, out var value) ? value as string ?? "" : "";
            return new List<string>(saved.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries));
        }

        private void RefreshRecentGames(bool show)
        {
            var recent = new List<GameItem>(RecentGamesLimit);
            if (show)
            {
                foreach (var id in ReadRecentGameIds())
                {
                    var game = catalog.Find(item => string.Equals(TileGameId(item), id, StringComparison.OrdinalIgnoreCase));
                    if (game != null) recent.Add(game);
                }
            }
            RecentGamesList.ItemsSource = recent;
            RecentGamesSection.Visibility = recent.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        internal void HandleLaunchArguments(string arguments)
        {
            const string prefix = "game:";
            if (string.IsNullOrEmpty(arguments) || !arguments.StartsWith(prefix, StringComparison.Ordinal)) return;
            var id = Uri.UnescapeDataString(arguments.Substring(prefix.Length));
            if (string.IsNullOrWhiteSpace(id)) return;
            pendingTileGame = id;
            OpenPendingTileGame();
        }

        private bool OpenPendingTileGame()
        {
            if (pendingTileGame == null || !catalogLoaded || playStarting || endingStream ||
                StreamView.Visibility == Visibility.Visible) return false;
            var match = catalog.Find(game => string.Equals(TileGameId(game), pendingTileGame, StringComparison.OrdinalIgnoreCase));
            pendingTileGame = null;
            if (match == null)
            {
                StatusText.Text = Ui.Text("TileMissing");
                return false;
            }
            SetSearchOpen(false);
            OpenGameDetails(match);
            return true;
        }

        private void OpenGameDetails(GameItem game, bool fromRecentGames = false)
        {
            pendingCoverFocus = null;
            openedFromRecentGames = fromRecentGames;
            selectedGame = game;
            GameTitle.Text = game.Title;
            GamePublisher.Text = game.Publisher ?? "";
            GameDescription.Text = game.Description ?? "";
            GameDescription.Visibility = string.IsNullOrWhiteSpace(game.Description) ? Visibility.Collapsed : Visibility.Visible;
            GameBanner.Source = CatalogCache.Image(game.BannerUri, 0);
            GameHero.Height = Math.Max(180, Math.Min(330, ActualHeight * 0.48));
            ShowDetails();
            RefreshPinButton();
            DetailScroll.ChangeView(null, 0, null, true);
            PlayButton.Focus(FocusState.Programmatic);
        }

        private static string TileGameId(GameItem game) => string.IsNullOrWhiteSpace(game.ProductId) ? game.TitleId : game.ProductId;

        private static string TileId(GameItem game)
        {
            var data = CryptographicBuffer.ConvertStringToBinary(TileGameId(game).ToUpperInvariant(), BinaryStringEncoding.Utf8);
            var hash = HashAlgorithmProvider.OpenAlgorithm(HashAlgorithmNames.Sha256).HashData(data);
            return "game_" + CryptographicBuffer.EncodeToHexString(hash).Substring(0, 32);
        }

        private void RefreshPinButton()
        {
            var game = selectedGame;
            var pinned = game != null && SecondaryTile.Exists(TileId(game));
            PinGameButton.Content = pinned ? Ui.Text("Pinned") : Ui.Text("Pin");
            PinGameButton.IsEnabled = game?.SquareArtUri != null && !pinned && !pinInProgress;
            PinGameButton.Visibility = game?.SquareArtUri != null || pinned ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void PinGame_Click(object sender, RoutedEventArgs e)
        {
            var game = selectedGame;
            if (game?.SquareArtUri == null || pinInProgress) return;
            var id = TileId(game);
            if (SecondaryTile.Exists(id)) { RefreshPinButton(); return; }
            pinInProgress = true;
            RefreshPinButton();
            StatusText.Text = Ui.Text("TileArt");
            try
            {
                var logo = await SaveTileArtAsync(game.SquareArtUri, id);
                if (selectedGame != game || GameDetailsView.Visibility != Visibility.Visible) return;
                var tile = new SecondaryTile(id, game.Title, "game:" + Uri.EscapeDataString(TileGameId(game)), logo, TileSize.Square150x150);
                tile.VisualElements.Square44x44Logo = logo;
                tile.VisualElements.ShowNameOnSquare150x150Logo = false;
                var pinned = await tile.RequestCreateAsync();
                if (selectedGame == game) StatusText.Text = pinned ? Ui.Text("PinDone") : "";
            }
            catch (Exception ex)
            {
                XcloudRtcClient.Log("tile: " + ex);
                if (selectedGame == game) StatusText.Text = Ui.Text("PinError");
            }
            finally
            {
                pinInProgress = false;
                RefreshPinButton();
            }
        }

        private static async Task<Uri> SaveTileArtAsync(Uri imageUri, string tileId)
        {
            var bytes = await XboxClient.DownloadTileArtAsync(imageUri);
            using (var input = new InMemoryRandomAccessStream())
            {
                using (var writer = new DataWriter(input))
                {
                    writer.WriteBytes(bytes);
                    await writer.StoreAsync();
                    writer.DetachStream();
                }
                input.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(input);
                const uint size = 300;
                var scale = size / (double)Math.Min(decoder.PixelWidth, decoder.PixelHeight);
                var width = Math.Max(size, (uint)Math.Round(decoder.PixelWidth * scale));
                var height = Math.Max(size, (uint)Math.Round(decoder.PixelHeight * scale));
                if (width > 4096 || height > 4096) throw new InvalidOperationException("A arte é estreita demais para um bloco.");
                var transform = new BitmapTransform
                {
                    ScaledWidth = width, ScaledHeight = height,
                    Bounds = new BitmapBounds { X = (width - size) / 2, Y = (height - size) / 2, Width = size, Height = size }
                };
                var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, transform,
                    ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync("TileAssets", CreationCollisionOption.OpenIfExists);
                var fileName = tileId + ".png";
                var file = await folder.CreateFileAsync(fileName, CreationCollisionOption.ReplaceExisting);
                using (var output = await file.OpenAsync(FileAccessMode.ReadWrite))
                {
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
                    encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, size, size, 96, 96, pixels.DetachPixelData());
                    await encoder.FlushAsync();
                }
                return new Uri("ms-appdata:///local/TileAssets/" + fileName);
            }
        }

        private void ShowDetails()
        {
            SettingsPanel.Visibility = Visibility.Collapsed;
            SearchBox.Visibility = Visibility.Collapsed;
            CatalogTopBar.Visibility = Visibility.Collapsed;
            CatalogView.Visibility = Visibility.Collapsed;
            GameDetailsView.Visibility = Visibility.Visible;
            UpdateBackNavigation();
        }

        private void Back_Click(object sender, RoutedEventArgs e) => ReturnToCatalog();

        private void ReturnToCatalog()
        {
            if (playStarting) return;
            var previous = selectedGame;
            selectedGame = null;
            GameBanner.Source = null;
            GameDetailsView.Visibility = Visibility.Collapsed;
            CatalogTopBar.Visibility = Visibility.Visible;
            CatalogView.Visibility = Visibility.Visible;
            SearchBox.Visibility = searchOpen ? Visibility.Visible : Visibility.Collapsed;
            StatusText.Text = "";
            if (previous != null) FocusCover(previous, openedFromRecentGames);
            UpdateBackNavigation();
        }

        private async void FocusCover(GameItem game, bool preferRecent = false)
        {
            pendingCoverFocus = game;
            await Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
            {
                if (pendingCoverFocus != game || CatalogView.Visibility != Visibility.Visible) return;
                if (preferRecent && RecentGamesSection.Visibility == Visibility.Visible)
                {
                    RecentGamesList.UpdateLayout();
                    RecentGamesList.ScrollIntoView(game);
                    RecentGamesList.UpdateLayout();
                    if (RecentGamesList.ContainerFromItem(game) is Control recentTile && recentTile.Focus(FocusState.Keyboard))
                    {
                        pendingCoverFocus = null;
                        return;
                    }
                }
                GamesList.UpdateLayout();
                GamesList.ScrollIntoView(game);
                GamesList.UpdateLayout();
                TryFocusCover(game);
            });
        }

        private void GamesList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs e)
        {
            if (e.InRecycleQueue || !(e.Item is GameItem game) || pendingCoverFocus != game) return;
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => TryFocusCover(game));
        }

        private void TryFocusCover(GameItem game)
        {
            if (pendingCoverFocus == game && CatalogView.Visibility == Visibility.Visible &&
                GamesList.ContainerFromItem(game) is Control tile && tile.Focus(FocusState.Keyboard))
                pendingCoverFocus = null;
        }

        private void RegisterBackNavigation(object sender, RoutedEventArgs e)
        {
            var system = SystemNavigationManager.GetForCurrentView();
            system.BackRequested -= OnBackRequested;
            system.BackRequested += OnBackRequested;
            Dispatcher.AcceleratorKeyActivated -= StreamAcceleratorKeyActivated;
            Dispatcher.AcceleratorKeyActivated += StreamAcceleratorKeyActivated;
            Window.Current.Activated -= StreamWindowActivated;
            Window.Current.Activated += StreamWindowActivated;
            UpdateBackNavigation();
        }

        private void UnregisterBackNavigation(object sender, RoutedEventArgs e)
        {
            var system = SystemNavigationManager.GetForCurrentView();
            system.BackRequested -= OnBackRequested;
            Dispatcher.AcceleratorKeyActivated -= StreamAcceleratorKeyActivated;
            Window.Current.Activated -= StreamWindowActivated;
            rtcClient?.SetMenuKeyDown(false);
            rtcClient?.ClearTriggerKeys();
            system.AppViewBackButtonVisibility = AppViewBackButtonVisibility.Collapsed;
        }

        private void UpdateBackNavigation()
        {
            var canGoBack = selectedGame != null || SettingsPanel.Visibility == Visibility.Visible || searchOpen;
            SystemNavigationManager.GetForCurrentView().AppViewBackButtonVisibility =
                canGoBack ? AppViewBackButtonVisibility.Visible : AppViewBackButtonVisibility.Collapsed;
        }

        private void OnBackRequested(object sender, BackRequestedEventArgs e)
        {
            e.Handled = TryNavigateBack();
        }

        private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.GamepadB && e.Key != VirtualKey.Escape) return;
            if (AppLanguageBox.IsDropDownOpen || LocaleBox.IsDropDownOpen || ServerRegionsBox.IsDropDownOpen || ResolutionBox.IsDropDownOpen || FpsBox.IsDropDownOpen)
                return;
            if (StreamView.Visibility == Visibility.Visible && StreamSidebar.Visibility != Visibility.Visible)
            {
                // Keep B in the RTC input pump and prevent XAML from treating it as Back.
                if (e.Key == VirtualKey.Escape) OpenStreamSidebar("Escape");
                e.Handled = true;
                return;
            }
            e.Handled = TryNavigateBack();
        }

        private void StreamAcceleratorKeyActivated(CoreDispatcher sender, AcceleratorKeyEventArgs e)
        {
            if (StreamView.Visibility != Visibility.Visible) return;
            bool down = e.EventType == CoreAcceleratorKeyEventType.KeyDown || e.EventType == CoreAcceleratorKeyEventType.SystemKeyDown;
            bool up = e.EventType == CoreAcceleratorKeyEventType.KeyUp || e.EventType == CoreAcceleratorKeyEventType.SystemKeyUp;
            if (!down && !up) return;

            if (e.VirtualKey == VirtualKey.GamepadMenu)
            {
                rtcClient?.SetMenuKeyDown(down);
                e.Handled = true;
            }
            else if (e.VirtualKey == VirtualKey.GamepadLeftTrigger || e.VirtualKey == VirtualKey.GamepadRightTrigger)
            {
                rtcClient?.SetTriggerKeyDown(e.VirtualKey == VirtualKey.GamepadLeftTrigger, down);
                e.Handled = StreamSidebar.Visibility != Visibility.Visible;
            }
        }

        private void StreamWindowActivated(object sender, Windows.UI.Core.WindowActivatedEventArgs e)
        {
            if (e.WindowActivationState != CoreWindowActivationState.Deactivated) return;
            rtcClient?.SetMenuKeyDown(false);
            rtcClient?.ClearTriggerKeys();
            if (TouchPadOverlay.Visibility == Visibility.Visible) ResetTouchPad();
            else rtcClient?.ClearVirtualPad();
        }

        private bool TryNavigateBack()
        {
            if (playStarting || endingStream) return true;
            if (StreamView.Visibility == Visibility.Visible)
            {
                if (SidebarSettingsView.Visibility == Visibility.Visible) CloseSidebarSettings(true);
                else if (StreamSidebar.Visibility == Visibility.Visible) CloseStreamSidebar();
                // Windows also generates BackRequested for Gamepad B. Never open the sidebar from this event.
                return true;
            }
            if (selectedGame != null) { ReturnToCatalog(); return true; }
            else if (SettingsPanel.Visibility == Visibility.Visible)
            {
                SettingsPanel.Visibility = Visibility.Collapsed;
                UpdateBackNavigation();
                SettingsButton.Focus(FocusState.Keyboard);
                return true;
            }
            else if (searchOpen) { SetSearchOpen(false); SearchButton.Focus(FocusState.Keyboard); return true; }
            return false;
        }

        private async void Play_Click(object sender, RoutedEventArgs e)
        {
            var game = selectedGame;
            if (game == null || playStarting || rtcClient != null) return;
            playStarting = true;
            PlayButton.IsEnabled = false;
            BackButton.IsEnabled = false;
            StatusText.Text = string.Format(Ui.Text("Starting"), game.Title);
            var video = CloudVideoPreferences.FromSettings(SelectedTag(ResolutionBox, null), SelectedTag(FpsBox, null));
            try
            {
                await EndActiveStreamAsync(false);
                var session = await client.StartCloudGameAsync(game.TitleId, video);
                activeSession = session;
                StatusText.Text = Ui.Text("Preparing");
                var authenticatedForStream = false;
                var webRtcStarted = false;
                for (var attempt = 0; attempt < 90; attempt++)
                {
                    await System.Threading.Tasks.Task.Delay(2000);
                    session.State = await client.PollSessionStateAsync(session);
                    StatusText.Text = Ui.Text("Preparing");
                    if (session.State == "ReadyToConnect" && !authenticatedForStream)
                    {
                        StatusText.Text = Ui.Text("Authorizing");
                        await client.ConnectCloudSessionAsync(session);
                        authenticatedForStream = true;
                    }
                    if (session.State == "Provisioned" && !webRtcStarted)
                    {
                        webRtcStarted = true;
                        StatusText.Text = Ui.Text("Connecting");
                        var stream = new XcloudRtcClient(client, session, Dispatcher);
                        rtcClient = stream;
                        var gamepads = Gamepad.Gamepads;
                        physicalGamepadConnected = gamepads != null && gamepads.Count > 0;
                        UpdateTouchPad();
                        stream.GameMenuRequested += () => Dispatcher.RunAsync(CoreDispatcherPriority.High, () =>
                        {
                            if (rtcClient != stream) return;
                            if (StreamView.Visibility == Visibility.Visible) OpenStreamSidebar("Menu do gamepad");
                            else stream.SetGameMenuOpen(false);
                        });
                        stream.StatusChanged += message => Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                        {
                            if (rtcClient == stream) StatusText.Text = message;
                        });
                        stream.ControllerStateChanged += connected => Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                        {
                            if (rtcClient != stream) return;
                            physicalGamepadConnected = connected;
                            ControllerText.Text = connected ? Ui.Text("Connected") :
                                TouchGamepadSetting.IsOn && touchPadRequested ? "" : Ui.Text("ConnectPad");
                            UpdateTouchPad();
                        });
                        nativeVideo = NativeVideoSession.TryCreate(NativeVideoPanel, video);
                        if (nativeVideo != null)
                        {
                            nativeVideoAspect = video.Width / (double)video.Height;
                            BeginGamePresentation();
                            GameDetailsView.Visibility = Visibility.Collapsed;
                            NativeVideoPanel.Visibility = Visibility.Visible;
                            StreamView.Visibility = Visibility.Visible;
                            FitNativeVideo(StreamView.ActualWidth, StreamView.ActualHeight);
                        }
                        var videoSource = await stream.StartAsync(nativeVideo);
                        if (rtcClient != stream) return;
                        if (nativeVideo == null) BeginGamePresentation();
                        StreamView.Visibility = Visibility.Visible;
                        GameDetailsView.Visibility = Visibility.Collapsed;
                        UpdateTouchPad();
                        if (videoSource != null) BindStreamSource(videoSource);
                        else
                        {
                            StatusText.Text = "";
                            UpdateStatsVisibility();
                        }
                    }
                    if (session.State == "Provisioned") break;
                    if (session.State == "Failed" || session.State == "Error") throw new InvalidOperationException("xCloud reported a failed session.");
                }
                if (rtcClient == null && activeSession != null)
                {
                    StatusText.Text = Ui.Text("NotReady");
                    await EndActiveStreamAsync(false);
                }
            }
            catch (Exception ex)
            {
                XcloudRtcClient.Log("play: " + ex);
                StatusText.Text = ex.Message;
                await EndActiveStreamAsync(false);
            }
            finally
            {
                playStarting = false;
                PlayButton.IsEnabled = true;
                BackButton.IsEnabled = true;
                OpenPendingTileGame();
            }
        }

        private async void EndStream_Click(object sender, RoutedEventArgs e)
        {
            if (endingStream) return;
            endingStream = true;
            EndStreamButton.IsEnabled = false;
            try
            {
                await EndActiveStreamAsync(true);
                var stopMessage = StatusText.Text;
                ReturnToCatalog();
                StatusText.Text = stopMessage;
            }
            finally
            {
                endingStream = false;
                EndStreamButton.IsEnabled = true;
                OpenPendingTileGame();
            }
        }

        private void StreamView_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (TouchPadOverlay.Visibility == Visibility.Visible) ResetTouchPad();
            SidebarPane.Width = Math.Min(306, Math.Max(1, e.NewSize.Width - 32));
            FitNativeVideo(e.NewSize.Width, e.NewSize.Height);
        }

        private void FitNativeVideo(double width, double height)
        {
            if (nativeVideo == null || nativeVideoAspect <= 0 || width <= 0 || height <= 0) return;
            NativeVideoPanel.Width = Math.Min(width, height * nativeVideoAspect);
            NativeVideoPanel.Height = NativeVideoPanel.Width / nativeVideoAspect;
            nativeVideo.SetViewport(NativeVideoPanel.Width, NativeVideoPanel.Height);
        }

        private void StopNativeVideo()
        {
            nativeVideo?.Dispose();
            nativeVideo = null;
            NativeVideoPanel.Visibility = Visibility.Collapsed;
        }

        private void BindStreamSource(IMediaSource videoSource)
        {
            StopNativeVideo();
            StatusText.Text = Ui.Text("Opening");
            if (videoSource is MediaStreamSource liveSource)
            {
                streamMediaSource = liveSource;
                try
                {
                    var previousBuffer = liveSource.BufferTime;
                    liveSource.BufferTime = TimeSpan.Zero;
                    XcloudRtcClient.Log("media: source buffer " + previousBuffer.TotalMilliseconds + " ms -> 0 ms");
                    if (Windows.Foundation.Metadata.ApiInformation.IsPropertyPresent(
                        "Windows.Media.Core.MediaStreamSource", "IsLive"))
                        liveSource.IsLive = true;
                }
                catch (Exception ex) { XcloudRtcClient.Log("media: could not reduce source buffer " + ex.Message); }
                if (logMobilePlayback)
                {
                    try { liveSource.SampleRequested += LogVideoSampleFormat; }
                    catch (Exception ex) { XcloudRtcClient.Log("media: source format unavailable " + ex.Message); }
                }
            }
            UpdateStatsVisibility();
            PeerVideo.SetMediaStreamSource(videoSource);
        }

        private void BeginGamePresentation()
        {
            try
            {
                if (Windows.System.Profile.AnalyticsInfo.VersionInfo.DeviceFamily == "Windows.Mobile")
                {
                    previousOrientation = DisplayInformation.AutoRotationPreferences;
                    DisplayInformation.AutoRotationPreferences = DisplayOrientations.Landscape | DisplayOrientations.LandscapeFlipped;
                }
                var view = ApplicationView.GetForCurrentView();
                enteredFullScreen = !view.IsFullScreenMode && view.TryEnterFullScreenMode();
                XcloudRtcClient.Log("media: fullscreen=" + view.IsFullScreenMode);
            }
            catch (Exception ex) { XcloudRtcClient.Log("media: fullscreen setup " + ex.Message); }
        }

        private void EndGamePresentation()
        {
            try
            {
                if (enteredFullScreen) ApplicationView.GetForCurrentView().ExitFullScreenMode();
            }
            catch (Exception ex) { XcloudRtcClient.Log("media: fullscreen restore " + ex.Message); }
            finally { enteredFullScreen = false; }
            try
            {
                if (previousOrientation.HasValue)
                    DisplayInformation.AutoRotationPreferences = previousOrientation.Value;
            }
            catch (Exception ex) { XcloudRtcClient.Log("media: orientation restore " + ex.Message); }
            finally { previousOrientation = null; }
        }

        private void StreamStats_Changed(object sender, RoutedEventArgs e)
        {
            if (!settingsReady) return;
            ApplicationData.Current.LocalSettings.Values["streamStatsVisible"] = StreamStatsToggle.IsChecked == true;
            UpdateStatsVisibility();
        }

        private void UpdateStatsVisibility()
        {
            StopStreamStats();
            if (StreamView.Visibility != Visibility.Visible) return;
            var showOverlay = StreamStatsToggle.IsChecked == true;
            // Keep monitoring native failures even when the PC overlay is hidden.
            if (!showOverlay && !logMobilePlayback && nativeVideo == null) return;
            if (showOverlay)
            {
                StreamStatsOverlay.Visibility = Visibility.Visible;
                rtcClient?.ReadInputStats(out _, out _);
                StreamStatsText.Text = "FPS —   RES —   RTT —\n" + VideoPathLabel;
            }
            streamStatsTimer.Interval = TimeSpan.FromSeconds(showOverlay || !logMobilePlayback ? 1 : 3);
            lastFpsSample = Stopwatch.GetTimestamp();
            lastNativeFrames = nativeVideo?.PresentedFrames ?? 0;
            nativeStats = nativeVideo?.ReadStats() ?? default(NativeVideoSession.Stats);
            nextPlaybackLog = lastFpsSample + Stopwatch.Frequency * 2;
            if (streamMediaSource != null)
            {
                try
                {
                    streamMediaSource.SampleRendered += StreamSource_SampleRendered;
                    observedStatsSource = streamMediaSource;
                }
                catch (Exception ex) { XcloudRtcClient.Log("stats: render callback unavailable " + ex.Message); }
            }
            streamStatsTimer.Start();
        }

        private void StopStreamStats()
        {
            statsRevision++;
            streamStatsTimer.Stop();
            if (observedStatsSource != null)
            {
                try { observedStatsSource.SampleRendered -= StreamSource_SampleRendered; }
                catch (Exception ex) { XcloudRtcClient.Log("stats: detach render callback " + ex.Message); }
                observedStatsSource = null;
            }
            Interlocked.Exchange(ref renderedSamples, 0);
            hasRenderedSamples = false;
            lastDecodedFrames = null;
            lastVideoStatsId = null;
            statsPing = null;
            statsDecodedFps = null;
            statsFailedLogged = false;
            StreamStatsOverlay.Visibility = Visibility.Collapsed;
        }

        private void StreamSource_SampleRendered(MediaStreamSource sender, MediaStreamSourceSampleRenderedEventArgs e)
        {
            Interlocked.Increment(ref renderedSamples);
        }

        private static void LogVideoSampleFormat(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs e)
        {
            if (!(e.Request.StreamDescriptor is VideoStreamDescriptor video)) return;
            try
            {
                sender.SampleRequested -= LogVideoSampleFormat;
                var format = video.EncodingProperties;
                XcloudRtcClient.Log(FormattableString.Invariant(
                    $"media: source format={format.Subtype}, sample size={format.Width}x{format.Height}"));
            }
            catch (Exception ex) { XcloudRtcClient.Log("media: source format unavailable " + ex.Message); }
        }

        private async void StreamStats_Tick(object sender, object e)
        {
            var stream = rtcClient;
            var revision = statsRevision;
            if (stream == null || StreamView.Visibility != Visibility.Visible) return;
            if (nativeVideo != null && nativeVideo.Failure < 0)
            {
                XcloudRtcClient.Log($"media: native D3D11 failed (0x{nativeVideo.Failure:X8}); switching to player");
                StopStreamStats();
                StopNativeVideo();
                try
                {
                    var source = await stream.WaitForVideoSourceAsync();
                    if (stream == rtcClient) BindStreamSource(source);
                }
                catch (Exception ex)
                {
                    if (stream == rtcClient) StatusText.Text = Ui.Text("Video") + ": " + ex.Message;
                }
                return;
            }
            var now = Stopwatch.GetTimestamp();
            var elapsed = (now - lastFpsSample) / (double)Stopwatch.Frequency;
            lastFpsSample = now;
            var rendered = Interlocked.Exchange(ref renderedSamples, 0);
            if (nativeVideo != null)
            {
                var previous = nativeStats;
                nativeStats = nativeVideo.ReadStats();
                statsDecodedFps = elapsed > 0
                    ? unchecked(nativeStats.Decoded - previous.Decoded) / elapsed : (double?)null;
                if (nativeStats.Width > 0 && nativeStats.Height > 0 &&
                    (nativeVideoAspect != nativeStats.Width / (double)nativeStats.Height))
                {
                    nativeVideoAspect = nativeStats.Width / (double)nativeStats.Height;
                    FitNativeVideo(StreamView.ActualWidth, StreamView.ActualHeight);
                }
                var total = nativeVideo.PresentedFrames;
                rendered = unchecked((int)(total - lastNativeFrames));
                lastNativeFrames = total;
            }
            if (!logMobilePlayback && StreamStatsOverlay.Visibility != Visibility.Visible) return;
            if (rendered > 0) hasRenderedSamples = true;
            double? fps = hasRenderedSamples && elapsed > 0 ? rendered / elapsed : (double?)null;
            if (statsNetworkInFlight == revision) return;
            statsNetworkInFlight = revision;
            try
            {
                var transport = await stream.GetStreamStatsAsync();
                if (stream != rtcClient || revision != statsRevision) return;
                var sampleTime = Stopwatch.GetTimestamp();
                var decodedElapsed = (sampleTime - lastDecodedSample) / (double)Stopwatch.Frequency;
                if (nativeVideo == null) statsDecodedFps = null;
                if (nativeVideo == null && decodedElapsed > 0 && lastDecodedFrames.HasValue && transport.DecodedFrames.HasValue &&
                    lastVideoStatsId == transport.VideoStatsId && transport.DecodedFrames.Value >= lastDecodedFrames.Value)
                    statsDecodedFps = (transport.DecodedFrames.Value - lastDecodedFrames.Value) / decodedElapsed;
                lastDecodedFrames = transport.DecodedFrames;
                lastVideoStatsId = transport.VideoStatsId;
                lastDecodedSample = sampleTime;
                statsPing = transport.RoundTripMilliseconds;
                if (logMobilePlayback && sampleTime >= nextPlaybackLog)
                {
                    nextPlaybackLog = sampleTime + Stopwatch.Frequency * 5;
                    var path = nativeVideo == null ? "player" : $"D3D11 NV12, busy drops total={nativeStats.Busy}, pacing={nativeStats.Pacing}, superseded/expired total={nativeStats.Replaced}, deferred presents total={nativeStats.Deferred}";
                    XcloudRtcClient.Log(FormattableString.Invariant(
                        $"stats: render fps={fps?.ToString("F1", CultureInfo.InvariantCulture) ?? "n/a"}, decode fps={statsDecodedFps?.ToString("F1", CultureInfo.InvariantCulture) ?? "n/a"}, size={StreamResolution("x")}, path={path}, codec={transport.Codec ?? "n/a"}, audio bytes={transport.AudioBytes}, audio output={XcloudRtcClient.AudioOutputStats()}, video bytes={transport.BytesReceived}, video packets lost={transport.LostPackets}, RTT={statsPing:F0} ms"));
                }
            }
            catch (Exception ex)
            {
                if (stream != rtcClient || revision != statsRevision) return;
                statsPing = null;
                if (nativeVideo == null) statsDecodedFps = null;
                if (!statsFailedLogged) XcloudRtcClient.Log("stats: WebRTC report unavailable " + ex.Message);
                statsFailedLogged = true;
            }
            finally
            {
                if (statsNetworkInFlight == revision) statsNetworkInFlight = -1;
                if (stream == rtcClient && revision == statsRevision && StreamStatsOverlay.Visibility == Visibility.Visible)
                    ShowStreamStats(stream, fps);
            }
        }

        private string StreamResolution(string separator)
        {
            if (nativeVideo != null)
                return nativeStats.Width > 0 && nativeStats.Height > 0
                    ? nativeStats.Width + separator + nativeStats.Height : "—";
            return PeerVideo.NaturalVideoWidth > 0 && PeerVideo.NaturalVideoHeight > 0
                ? PeerVideo.NaturalVideoWidth + separator + PeerVideo.NaturalVideoHeight : "—";
        }

        private string VideoPathLabel => Ui.Text("Video") + ": " + (nativeVideo == null ? Ui.Text("Legacy") :
            nativeVideo.PresentedFrames > 0 ? "D3D11 NV12 · " + (nativeStats.Pacing ? "DXGI sync" : Ui.Text("Direct")) : Ui.Text("Waiting"));

        private void ShowStreamStats(XcloudRtcClient stream, double? renderedFps)
        {
            var fps = renderedFps ?? statsDecodedFps;
            var fpsLabel = !renderedFps.HasValue && statsDecodedFps.HasValue ? "FPS DEC" : "FPS";
            var resolution = StreamResolution("×");
            var fpsText = fps.HasValue ? fps.Value.ToString("F0", CultureInfo.CurrentCulture) : "—";
            var decodedText = renderedFps.HasValue && statsDecodedFps.HasValue
                ? "   DEC " + statsDecodedFps.Value.ToString("F0", CultureInfo.CurrentCulture) : "";
            var pingText = statsPing.HasValue ? statsPing.Value.ToString("F0", CultureInfo.CurrentCulture) + " ms" : "—";
            stream.ReadInputStats(out var delay, out var interval);
            var local = delay.HasValue ? delay.Value.ToString("F2", CultureInfo.CurrentCulture) + " ms" : "—";
            var gap = interval.HasValue ? interval.Value.ToString("F1", CultureInfo.CurrentCulture) + " ms" : "—";
            StreamStatsText.Text = fpsLabel + " " + fpsText + decodedText + "   " + resolution + "   RTT " + pingText +
                "\n" + Ui.Text("LocalInput") + " " + local + "   " + Ui.Text("InputInterval") + " " + gap +
                "\n" + VideoPathLabel;
        }

        private void StreamEdge_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (edgePointerId.HasValue) return;
            var point = e.GetCurrentPoint(StreamTouchLayer);
            if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch && !point.Properties.IsLeftButtonPressed) return;
            if (point.Position.X > 76 || !StreamTouchLayer.CapturePointer(e.Pointer)) return;
            edgePointerId = e.Pointer.PointerId;
            edgeStart = point.Position;
            var tabOrigin = StreamMenuTab.TransformToVisual(StreamTouchLayer).TransformPoint(new Point());
            pressedMenuTab = new Rect(tabOrigin.X, tabOrigin.Y, StreamMenuTab.ActualWidth, StreamMenuTab.ActualHeight).Contains(edgeStart);
            e.Handled = true;
        }

        private void StreamEdge_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (edgePointerId != e.Pointer.PointerId) return;
            var point = e.GetCurrentPoint(StreamTouchLayer).Position;
            if (!IsSidebarSwipe(point)) return;
            OpenSidebarFromPointer(e, "deslize");
        }

        private bool IsSidebarSwipe(Point point)
        {
            var dx = point.X - edgeStart.X;
            return dx >= 38 && dx >= Math.Abs(point.Y - edgeStart.Y) * 1.25;
        }

        private void StreamEdge_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (edgePointerId != e.Pointer.PointerId) return;
            var point = e.GetCurrentPoint(StreamTouchLayer).Position;
            if (IsSidebarSwipe(point)) OpenSidebarFromPointer(e, "deslize");
            else if (pressedMenuTab && Math.Abs(point.X - edgeStart.X) < 12 && Math.Abs(point.Y - edgeStart.Y) < 12)
                OpenSidebarFromPointer(e, "toque na aba");
            else StreamEdge_PointerEnded(sender, e);
        }

        private void OpenSidebarFromPointer(PointerRoutedEventArgs e, string source)
        {
            edgePointerId = null;
            StreamTouchLayer.ReleasePointerCapture(e.Pointer);
            OpenStreamSidebar(source);
            e.Handled = true;
        }

        private void StreamEdge_PointerEnded(object sender, PointerRoutedEventArgs e)
        {
            if (edgePointerId == e.Pointer.PointerId) edgePointerId = null;
        }

        private void OpenStreamSidebar(string source)
        {
            if (StreamView.Visibility != Visibility.Visible) return;
            rtcClient?.SetGameMenuOpen(true);
            if (StreamSidebar.Visibility == Visibility.Visible) return;
            StreamSidebar.Visibility = Visibility.Visible;
            UpdateTouchPad();
            XcloudRtcClient.Log("sidebar: aberta por " + source);
            ResumeButton.Focus(FocusState.Keyboard);
        }

        private void CloseStreamSidebar()
        {
            CloseSidebarSettings(false);
            StreamSidebar.Visibility = Visibility.Collapsed;
            rtcClient?.SetGameMenuOpen(false);
            UpdateTouchPad();
        }

        private void Resume_Click(object sender, RoutedEventArgs e) => CloseStreamSidebar();
        private void SidebarBackdrop_Tapped(object sender, TappedRoutedEventArgs e) => CloseStreamSidebar();

        private void StreamSettings_Click(object sender, RoutedEventArgs e)
        {
            CatalogSettingsHost.Children.Remove(SettingsPanel);
            SidebarSettingsHost.Children.Add(SettingsPanel);
            SettingsPanel.MaxHeight = double.PositiveInfinity;
            SettingsPanel.Margin = new Thickness(0);
            SettingsPanel.Visibility = Visibility.Visible;
            SidebarHeading.Text = Ui.Text("Settings");
            SidebarActions.Visibility = Visibility.Collapsed;
            SidebarSettingsView.Visibility = Visibility.Visible;
            SettingsPanel.ChangeView(null, 0, null, true);
            SidebarSettingsBack.Focus(FocusState.Keyboard);
        }

        private void SidebarSettingsBack_Click(object sender, RoutedEventArgs e) => CloseSidebarSettings(true);

        private void CloseSidebarSettings(bool restoreFocus)
        {
            if (SidebarSettingsView.Visibility != Visibility.Visible) return;
            SettingsPanel.Visibility = Visibility.Collapsed;
            SidebarSettingsHost.Children.Remove(SettingsPanel);
            CatalogSettingsHost.Children.Add(SettingsPanel);
            SettingsPanel.MaxHeight = 260;
            SettingsPanel.Margin = new Thickness(0, 0, 0, 12);
            SidebarSettingsView.Visibility = Visibility.Collapsed;
            SidebarActions.Visibility = Visibility.Visible;
            SidebarHeading.Text = Ui.Text("Playing");
            if (restoreFocus) StreamSettingsButton.Focus(FocusState.Keyboard);
        }

        private void PeerVideo_MediaOpened(object sender, RoutedEventArgs e)
        {
            if (rtcClient == null) return;
            XcloudRtcClient.Log(FormattableString.Invariant(
                $"media: player opened; decoded={PeerVideo.NaturalVideoWidth}x{PeerVideo.NaturalVideoHeight}, viewport={StreamView.ActualWidth:F0}x{StreamView.ActualHeight:F0} DIP"));
            StatusText.Text = "";
        }

        private void PeerVideo_MediaFailed(object sender, ExceptionRoutedEventArgs e)
        {
            if (rtcClient == null) return;
            XcloudRtcClient.Log("media: player failed " + e.ErrorMessage);
            StatusText.Text = Ui.Text("Video") + ": " + e.ErrorMessage;
        }

        public async System.Threading.Tasks.Task ShutdownStreamAsync()
        {
            await EndActiveStreamAsync(false, 2500);
        }

        private async System.Threading.Tasks.Task EndActiveStreamAsync(bool updateStatus, int stopTimeoutMilliseconds = 0)
        {
            var session = activeSession;
            string stopError = null;
            activeSession = null;
            var stream = rtcClient;
            rtcClient = null;
            CloseStreamSidebar();
            StopStreamStats();
            StopNativeVideo();
            streamMediaSource = null;
            try { PeerVideo.Source = null; }
            catch (Exception ex) { XcloudRtcClient.Log("media: clearing source failed " + ex); }
            finally { stream?.Dispose(); }
            StreamView.Visibility = Visibility.Collapsed;
            EndGamePresentation();
            if (selectedGame != null) ShowDetails();
            ControllerText.Text = "";
            if (session != null)
            {
                try
                {
                    var stopTask = client.StopSessionAsync(session);
                    if (stopTimeoutMilliseconds > 0)
                        await System.Threading.Tasks.Task.WhenAny(stopTask, System.Threading.Tasks.Task.Delay(stopTimeoutMilliseconds));
                    else await stopTask;
                }
                catch (Exception ex) { stopError = Ui.Text("StopError") + ": " + ex.Message; }
            }
            if (updateStatus) StatusText.Text = stopError ?? "";
        }

    }
}
