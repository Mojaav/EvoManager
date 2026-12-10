using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using EvoManager.Models;
using EvoManager.Services;
using Microsoft.Win32;
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using DragEventArgs = System.Windows.DragEventArgs;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;
using Brush = System.Windows.Media.Brush;

namespace EvoManager;

public partial class MainWindow : Window
{
    private readonly ContentLibrary _library = new();
    private readonly TargetPathStore _targetPathStore = new();
    private readonly EvoForgeBridge _evoForge = new();
    private readonly Ac1Converter _converter = new();
    private readonly ObservableCollection<ContentItem> _items = [];
    private readonly ObservableCollection<CarCatalogEntry> _cars = [];
    private readonly ObservableCollection<TrackCatalogEntry> _tracks = [];
    private readonly ICollectionView _itemsView;
    private ICollectionView _carsView = null!;
    private ICollectionView _tracksView = null!;
    private string _currentPage = "library";
    private string _catalogSource = "Catalogue embarqué";
    private CarCatalogEntry? _selectedCar;
    private TrackCatalogEntry? _selectedTrack;
    private Ac1CarInfo? _converterCar;
    private string _converterAnalyzedSource = "";
    private string? _converterPackagePath;
    private CancellationTokenSource? _converterCancellation;
    private bool _converterBusy;
    private ContentItem? SelectedItem => ContentGrid.SelectedItem as ContentItem;

    public MainWindow()
    {
        InitializeComponent();
        _itemsView = CollectionViewSource.GetDefaultView(_items);
        _itemsView.Filter = FilterItem;
        ContentGrid.ItemsSource = _itemsView;
        _carsView = CollectionViewSource.GetDefaultView(_cars);
        _carsView.Filter = FilterCar;
        CarsListBox.ItemsSource = _carsView;
        _tracksView = CollectionViewSource.GetDefaultView(_tracks);
        _tracksView.Filter = FilterTrack;
        TracksListBox.ItemsSource = _tracksView;
        try
        {
            foreach (var item in _library.Load()) _items.Add(item);
            var gameCatalog = new GameContentCatalog().Load();
            _catalogSource = gameCatalog.Source;
            foreach (var car in gameCatalog.Cars) _cars.Add(car);
            foreach (var track in gameCatalog.Tracks) _tracks.Add(track);
            RefreshModCarCatalog();
            ShowPage("library");
            UpdateCounters();
        }
        catch (Exception ex)
        {
            ShowError("Chargement du catalogue", ex);
        }
    }

    private bool FilterItem(object value)
    {
        if (value is not ContentItem item) return false;
        var query = SearchTextBox?.Text?.Trim();
        if (!string.IsNullOrEmpty(query) && !string.Join(" ", item.Name, item.Category, item.Version, item.Author).Contains(query, StringComparison.CurrentCultureIgnoreCase)) return false;
        var category = (CategoryFilter?.SelectedItem as ComboBoxItem)?.Content?.ToString();
        return string.IsNullOrWhiteSpace(category) || category == "Toutes catégories" || item.Category == category;
    }

    private bool FilterCar(object value)
    {
        if (value is not CarCatalogEntry car) return false;
        var query = SearchTextBox?.Text?.Trim();
        if (!string.IsNullOrEmpty(query) && !string.Join(" ", car.Name, car.Brand, car.Year, car.Category).Contains(query, StringComparison.CurrentCultureIgnoreCase)) return false;
        var category = (CategoryFilter?.SelectedItem as ComboBoxItem)?.Content?.ToString();
        return string.IsNullOrWhiteSpace(category) || category == "Toutes catégories" || car.Category == category;
    }

    private bool FilterTrack(object value)
    {
        if (value is not TrackCatalogEntry track) return false;
        var query = SearchTextBox?.Text?.Trim();
        return string.IsNullOrEmpty(query) || string.Join(" ", track.Name, track.Country).Contains(query, StringComparison.CurrentCultureIgnoreCase);
    }

    private void RefreshModCarCatalog()
    {
        foreach (var oldMod in _cars.Where(car => car.Category == "Mod").ToList()) _cars.Remove(oldMod);
        var modsDirectory = GamePathDetector.GetModsDirectory();
        if (!Directory.Exists(modsDirectory)) return;

        // EvoForge already lists installed mod cars with their real names. The package
        // file name is the EvoForge car id, so only add a fallback entry when that id
        // is not in the catalogue yet.
        var knownIds = new HashSet<string>(_cars.Select(car => NormalizeCarId(car.Id)), StringComparer.OrdinalIgnoreCase);
        var knownNames = new HashSet<string>(_cars.Select(car => NormalizeCarName(car.Name)), StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(modsDirectory, "*.kspkg", SearchOption.TopDirectoryOnly).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (knownIds.Contains(NormalizeCarId(name)) || knownNames.Contains(NormalizeCarName(name))) continue;
            _cars.Add(new CarCatalogEntry { Id = name, Name = name, Brand = "Mod", Category = "Mod" });
            knownIds.Add(NormalizeCarId(name));
        }
        _carsView?.Refresh();
    }

    private static string NormalizeCarId(string value)
    {
        var sanitized = new string(value.ToLowerInvariant().Select(character => char.IsLetterOrDigit(character) ? character : '_').ToArray());
        return string.Join('_', sanitized.Split('_', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string NormalizeCarName(string value) =>
        string.Join(' ', new string(value.ToLowerInvariant().Select(character => char.IsLetterOrDigit(character) ? character : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private void LibraryNavButton_Click(object sender, RoutedEventArgs e) => ShowPage("library");
    private void CarsNavButton_Click(object sender, RoutedEventArgs e) => ShowPage("cars");
    private void TracksNavButton_Click(object sender, RoutedEventArgs e) => ShowPage("tracks");
    private void ConverterNavButton_Click(object sender, RoutedEventArgs e) => ShowPage("converter");

    private void ShowPage(string page)
    {
        _currentPage = page;
        LibraryContent.Visibility = page == "library" ? Visibility.Visible : Visibility.Collapsed;
        CarsContent.Visibility = page == "cars" ? Visibility.Visible : Visibility.Collapsed;
        TracksContent.Visibility = page == "tracks" ? Visibility.Visible : Visibility.Collapsed;
        ConverterContent.Visibility = page == "converter" ? Visibility.Visible : Visibility.Collapsed;
        LibraryActionsPanel.Visibility = page == "library" ? Visibility.Visible : Visibility.Collapsed;
        CatalogLaunchPanel.Visibility = page is "cars" or "tracks" ? Visibility.Visible : Visibility.Collapsed;
        SearchTextBox.IsEnabled = page != "converter";
        CategoryFilter.Visibility = page == "converter" ? Visibility.Collapsed : Visibility.Visible;
        SearchTextBox.ToolTip = page switch
        {
            "cars" => "Rechercher une voiture ou une marque",
            "tracks" => "Rechercher un circuit ou un pays",
            "converter" => "Le convertisseur utilise son propre champ de source",
            _ => "Rechercher un contenu"
        };
        PageTitleText.Text = page switch
        {
            "cars" => "VOITURES",
            "tracks" => "CIRCUITS",
            "converter" => "CONVERTISSEUR",
            _ => "VOTRE GARAGE"
        };
        PageSubtitleText.Text = page switch
        {
            "cars" => "Catalogue EVO, voitures d’usine et mods installés. Sélectionne ton châssis.",
            "tracks" => "Tous les circuits disponibles, prêts pour une session directe.",
            "converter" => "Transforme un mod Assetto Corsa 1 en package EVO, entièrement sur ce PC.",
            _ => "Contenus, voitures et circuits Assetto Corsa EVO — sans quitter le bureau."
        };
        SetNavActive(LibraryNavButton, page == "library");
        SetNavActive(CarsNavButton, page == "cars");
        SetNavActive(TracksNavButton, page == "tracks");
        SetNavActive(ConverterNavButton, page == "converter");
        CategoryFilter.Items.Clear();
        CategoryFilter.Items.Add(new ComboBoxItem { Content = "Toutes catégories" });
        if (page == "library")
        {
            foreach (var category in new[] { "Voiture", "Circuit", "Mod", "Autre" })
                CategoryFilter.Items.Add(new ComboBoxItem { Content = category });
            CategoryFilter.Visibility = Visibility.Visible;
        }
        else if (page == "cars")
        {
            foreach (var category in new[] { "Route", "Course", "Mod" })
                CategoryFilter.Items.Add(new ComboBoxItem { Content = category });
            CategoryFilter.Visibility = Visibility.Visible;
        }
        else
        {
            CategoryFilter.Visibility = Visibility.Collapsed;
        }
        CategoryFilter.SelectedIndex = 0;
        SearchTextBox.Clear();
        if (page == "cars") CountText.Text = $"{_cars.Count} VOITURES · {_catalogSource}";
        else if (page == "tracks") CountText.Text = $"{_tracks.Count} CIRCUITS · {_catalogSource}";
        else if (page == "converter") CountText.Text = "AC1 → EVO";
        else UpdateCounters();
        _itemsView.Refresh();
        _carsView.Refresh();
        _tracksView.Refresh();
        UpdateCatalogSelection();
    }

    private void SetNavActive(System.Windows.Controls.Button button, bool active)
    {
        button.Background = (Brush)FindResource(active ? "NavActiveBrush" : "TransparentBrush");
        button.BorderBrush = (Brush)FindResource(active ? "AccentBrush" : "TransparentBrush");
        button.Foreground = (Brush)FindResource(active ? "TextBrush" : "MutedBrush");
    }

    private void CarsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedCar = CarsListBox.SelectedItem as CarCatalogEntry;
        UpdateCatalogSelection();
    }

    private void TracksListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedTrack = TracksListBox.SelectedItem as TrackCatalogEntry;
        UpdateCatalogSelection();
    }


    private void UpdateCatalogSelection()
    {
        var car = _selectedCar?.Name;
        var track = _selectedTrack?.Name;
        SessionSelectionText.Text = (car, track) switch
        {
            (not null, not null) => $"{car}  ·  {track}",
            (not null, null) => $"Voiture : {car}  ·  choisis un circuit",
            (null, not null) => $"Circuit : {track}  ·  choisis une voiture",
            _ => "Choisis une voiture et un circuit"
        };
        LaunchGameButton.IsEnabled = car is not null && track is not null;
    }

    private void LaunchGameButton_Click(object sender, RoutedEventArgs e) => _ = LaunchSessionAsync();

    private async Task LaunchSessionAsync()
    {
        if (_selectedCar is null || _selectedTrack is null) return;
        if (IsGameRunning())
        {
            MessageBox.Show(this, "Assetto Corsa EVO est déjà ouvert. Ferme-le avant de lancer une nouvelle session depuis EvoManager.", "EVO est déjà lancé", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var originalContent = LaunchGameButton.Content;
        LaunchGameButton.IsEnabled = false;
        LaunchGameButton.Content = "Préparation…";
        SessionSelectionText.Text = $"Préparation de {_selectedCar.Name} sur {_selectedTrack.Name}…";
        try
        {
            var result = await _evoForge.LaunchAsync(_selectedCar.Id, _selectedCar.Name, _selectedTrack.Id, _selectedTrack.Name);

            if (result.Status == ForgeLaunchStatus.Unavailable && TryStartEvoForge())
            {
                LaunchGameButton.Content = "Démarrage d’EvoForge…";
                SessionSelectionText.Text = "EvoForge démarre, la session suivra automatiquement…";
                if (await _evoForge.WaitUntilAvailableAsync(TimeSpan.FromSeconds(35)))
                    result = await _evoForge.LaunchAsync(_selectedCar.Id, _selectedCar.Name, _selectedTrack.Id, _selectedTrack.Name);
            }

            if (result.Status == ForgeLaunchStatus.Unavailable)
            {
                var fallback = MessageBox.Show(this,
                    "EvoForge n’a pas pu être joint, donc la session directe n’est pas possible.\n\nLancer EVO par Steam à la place ? Le jeu s’ouvrira sur son menu et il faudra choisir la voiture et le circuit à la main.",
                    "Lancement direct indisponible", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (fallback == MessageBoxResult.Yes)
                {
                    Process.Start(new ProcessStartInfo { FileName = "steam://run/3058630", UseShellExecute = true });
                    return;
                }
                SessionSelectionText.Text = "Lancement annulé : EvoForge est requis pour la session directe.";
                return;
            }

            if (result.Status == ForgeLaunchStatus.Success)
            {
                SessionSelectionText.Text = $"{_selectedCar.Name}  ·  {_selectedTrack.Name}  ·  lancement direct demandé";
                MessageBox.Show(this, result.Message, "Session directe", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else if (result.Status == ForgeLaunchStatus.GameRunning)
            {
                SessionSelectionText.Text = "EVO est déjà en cours d’exécution.";
                MessageBox.Show(this, result.Message, "EVO est déjà lancé", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                SessionSelectionText.Text = "La session directe a échoué.";
                var details = result.Details.Count > 0 ? "\n\n" + string.Join("\n", result.Details.Take(8)) : "";
                MessageBox.Show(this, result.Message + details, "Lancement direct impossible", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            SessionSelectionText.Text = "La session directe a échoué.";
            ShowError("Lancement direct de la session", ex);
        }
        finally
        {
            LaunchGameButton.Content = originalContent;
            UpdateCatalogSelection();
            if (_selectedCar is not null && _selectedTrack is not null)
                SessionSelectionText.Text = $"{_selectedCar.Name}  ·  {_selectedTrack.Name}";
        }
    }

    private static bool TryStartEvoForge()
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "evoforge://open", UseShellExecute = true });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var hasSavedPath = false;
        try
        {
            var savedPath = _targetPathStore.Load();
            if (!string.IsNullOrWhiteSpace(savedPath))
            {
                ApplyTargetPath(savedPath, "Dossier mémorisé sur cet ordinateur");
                hasSavedPath = true;
            }
        }
        catch (Exception ex)
        {
            TargetPathStatusText.Text = $"Lecture du chemin mémorisé impossible : {ex.Message}";
        }

        if (!hasSavedPath) await DetectTargetPathAsync(showNotFoundMessage: false);
        await TryLoadEvoForgeCatalogAsync();
    }

    private async Task TryLoadEvoForgeCatalogAsync()
    {
        try
        {
            var catalog = await _evoForge.TryLoadCatalogAsync();
            if (catalog is null) return;

            _selectedCar = null;
            _selectedTrack = null;
            CarsListBox.SelectedItem = null;
            TracksListBox.SelectedItem = null;
            _cars.Clear();
            _tracks.Clear();
            _catalogSource = catalog.Source;
            foreach (var car in catalog.Cars) _cars.Add(car);
            foreach (var track in catalog.Tracks) _tracks.Add(track);
            RefreshModCarCatalog();
            _carsView.Refresh();
            _tracksView.Refresh();
            if (_currentPage == "cars") CountText.Text = $"{_cars.Count} VOITURES · {_catalogSource}";
            else if (_currentPage == "tracks") CountText.Text = $"{_tracks.Count} CIRCUITS · {_catalogSource}";
            UpdateCounters();
            UpdateCatalogSelection();
        }
        catch (Exception)
        {
            // EvoForge reste optionnel : le catalogue embarqué demeure utilisable.
        }
    }

    private void Window_PreviewDragEnter(object sender, DragEventArgs e)
    {
        var files = GetDroppedFiles(e);
        DropOverlay.Visibility = files.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    private void Window_PreviewDragLeave(object sender, DragEventArgs e)
    {
        if (!IsMouseOver) DropOverlay.Visibility = Visibility.Collapsed;
    }

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        var files = GetDroppedFiles(e);
        e.Effects = files.Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_PreviewDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        var files = GetDroppedFiles(e);
        e.Handled = true;
        if (files.Length == 0) return;

        var errors = new List<string>();
        var installedCount = 0;
        var waitingForGameClose = false;
        var gameIsRunning = IsGameRunning();
        foreach (var file in files)
        {
            if (!ArchiveFormats.IsSupported(file))
            {
                errors.Add($"{Path.GetFileName(file)} : format non pris en charge (ZIP, RAR, 7z ou .kspkg).");
                continue;
            }

            ContentItem? item = null;
            try
            {
                item = _library.Import(file, Path.GetFileNameWithoutExtension(file), ArchiveFormats.IsPackage(file) ? "Voiture" : "Mod", "1.0", "Inconnu");
                _items.Add(item);
                if (gameIsRunning)
                {
                    waitingForGameClose = true;
                    continue;
                }

                installedCount += _library.InstallModPackages(item, GamePathDetector.GetModsDirectory());
                RefreshModCarCatalog();
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(file)} : {ex.Message}");
            }
        }

        SaveLibrary();
        _itemsView.Refresh();
        if (installedCount > 0 || waitingForGameClose || errors.Count > 0)
        {
            var message = installedCount > 0 ? $"{installedCount} package(s) installé(s) dans {GamePathDetector.GetModsDirectory()}." : "Aucun package n’a été installé automatiquement.";
            if (waitingForGameClose) message += "\nLe jeu est ouvert : les archives ont été ajoutées à la bibliothèque, ferme EVO puis installe-les pour éviter de perturber la session.";
            if (errors.Count > 0) message += "\n\n" + string.Join("\n", errors);
            MessageBox.Show(this, message, "Import par glisser-déposer", MessageBoxButton.OK, errors.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
    }

    private static string[] GetDroppedFiles(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return [];
        return e.Data.GetData(DataFormats.FileDrop) as string[] ?? [];
    }

    private static bool IsGameRunning()
    {
        var processes = Process.GetProcessesByName("AssettoCorsaEVO");
        try { return processes.Length > 0; }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private async void DetectButton_Click(object sender, RoutedEventArgs e) => await DetectTargetPathAsync(showNotFoundMessage: true);

    private async Task DetectTargetPathAsync(bool showNotFoundMessage)
    {
        DetectButton.IsEnabled = false;
        TargetPathStatusText.Text = "Recherche dans Steam et le registre Windows…";
        try
        {
            var detectedPath = await Task.Run(GamePathDetector.Detect);
            if (string.IsNullOrWhiteSpace(detectedPath))
            {
                TargetPathStatusText.Text = "Jeu non détecté — choisissez son dossier manuellement.";
                if (showNotFoundMessage)
                    MessageBox.Show(this, "Assetto Corsa EVO n’a pas été trouvé dans les bibliothèques Steam ni dans le registre Windows. Vous pouvez choisir son dossier avec « Parcourir ».", "Jeu introuvable", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            ApplyTargetPath(detectedPath, "Assetto Corsa EVO détecté automatiquement");
        }
        catch (Exception ex)
        {
            TargetPathStatusText.Text = "Détection impossible — sélectionnez le dossier manuellement.";
            if (showNotFoundMessage) ShowError("Détection du dossier du jeu", ex);
        }
        finally
        {
            DetectButton.IsEnabled = true;
        }
    }

    private void ApplyTargetPath(string path, string status)
    {
        DestinationTextBox.Text = path;
        DestinationTextBox.Foreground = (System.Windows.Media.Brush)FindResource("TextBrush");
        TargetPathStatusText.Text = status;
        _targetPathStore.Save(path);
    }

    private void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Importer un contenu Assetto Corsa EVO",
            Filter = ArchiveFormats.DialogFilter,
            Multiselect = true
        };
        if (dialog.ShowDialog(this) != true) return;

        var imported = 0;
        foreach (var file in dialog.FileNames)
        {
            try
            {
                var category = ArchiveFormats.IsPackage(file) ? "Voiture" : "Mod";
                var item = _library.Import(file, Path.GetFileNameWithoutExtension(file), category, "1.0", "Inconnu");
                _items.Add(item);
                imported++;
            }
            catch (Exception ex)
            {
                ShowError($"Import impossible : {Path.GetFileName(file)}", ex);
            }
        }
        SaveLibrary();
        UpdateCounters();
        if (imported > 0) MessageBox.Show(this, $"{imported} archive(s) ajoutée(s) à la bibliothèque. Vous pouvez modifier les informations en sélectionnant un élément.", "Import terminé", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Sélectionnez le dossier du jeu ou un dossier cible d’installation",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
            InitialDirectory = Directory.Exists(DestinationTextBox.Text) ? DestinationTextBox.Text : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            try
            {
                ApplyTargetPath(dialog.SelectedPath, "Dossier choisi manuellement et mémorisé");
            }
            catch (Exception ex) { ShowError("Enregistrement du dossier", ex); }
        }
    }

    private void InstallButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item is null) return;
        if (item.IsInstalled)
        {
            var answer = MessageBox.Show(this, $"Désinstaller « {item.Name} » ? Les fichiers modifiés depuis l’installation seront conservés.", "Confirmer la désinstallation", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
            try
            {
                var (removed, changed) = _library.Uninstall(item);
                RefreshModCarCatalog();
                SaveLibrary();
                _itemsView.Refresh();
                UpdateSelection();
                MessageBox.Show(this, $"Désinstallation terminée. {removed} fichier(s) supprimé(s), {changed} fichier(s) modifié(s) conservé(s).", "Désinstallation", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { ShowError("Désinstallation impossible", ex); }
            return;
        }

        bool isModPackage;
        try { isModPackage = _library.ContainsModPackages(item); }
        catch (Exception ex) { ShowError("Lecture du contenu impossible", ex); return; }

        var destination = isModPackage ? GamePathDetector.GetModsDirectory() : DestinationTextBox.Text;
        if (!isModPackage && string.IsNullOrWhiteSpace(destination))
        {
            MessageBox.Show(this, "Choisissez d’abord un dossier cible.", "Dossier requis", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (isModPackage && IsGameRunning())
        {
            MessageBox.Show(this, "Ferme Assetto Corsa EVO avant d’installer un mod : le jeu peut planter si ses packages changent pendant une session.", "Jeu en cours d’exécution", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var confirm = MessageBox.Show(this, $"Installer « {item.Name} » dans :\n{destination}\n\nLes fichiers existants ne seront jamais remplacés.", "Confirmer l’installation", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;
        try
        {
            var count = isModPackage ? _library.InstallModPackages(item, destination) : _library.Install(item, destination);
            if (isModPackage) RefreshModCarCatalog();
            SaveLibrary();
            _itemsView.Refresh();
            UpdateSelection();
            MessageBox.Show(this, $"Installation terminée : {count} fichier(s) déployé(s).", "Installation", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { ShowError("Installation impossible", ex); }
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item is null) return;
        if (item.IsInstalled)
        {
            MessageBox.Show(this, "Désinstallez d’abord ce contenu avant de le supprimer de la bibliothèque.", "Contenu installé", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (MessageBox.Show(this, $"Supprimer « {item.Name} » et son archive de la bibliothèque ?", "Confirmer la suppression", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        _library.Delete(item);
        _items.Remove(item);
        SaveLibrary();
        UpdateCounters();
        UpdateSelection();
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _itemsView?.Refresh();
        _carsView?.Refresh();
        _tracksView?.Refresh();
    }

    private void CategoryFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _itemsView?.Refresh();
        _carsView?.Refresh();
    }

    private void ContentGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelection();

    private void UpdateSelection()
    {
        var item = SelectedItem;
        var hasItem = item is not null;
        NameTextBox.IsEnabled = hasItem;
        CategoryEditCombo.IsEnabled = hasItem;
        VersionTextBox.IsEnabled = hasItem;
        AuthorTextBox.IsEnabled = hasItem;
        SaveDetailsButton.IsEnabled = hasItem;
        DeleteButton.IsEnabled = hasItem && !item!.IsInstalled;
        InstallButton.IsEnabled = hasItem;
        if (item is null)
        {
            NameTextBox.Text = "";
            VersionTextBox.Text = "";
            AuthorTextBox.Text = "";
            InstallButton.Content = "Installer";
            return;
        }
        NameTextBox.Text = item.Name;
        VersionTextBox.Text = item.Version;
        AuthorTextBox.Text = item.Author;
        CategoryEditCombo.SelectedItem = CategoryEditCombo.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(option => string.Equals(option.Content?.ToString(), item.Category, StringComparison.OrdinalIgnoreCase))
            ?? CategoryEditCombo.Items.OfType<ComboBoxItem>().Last();
        InstallButton.Content = item.IsInstalled ? "Désinstaller" : "Installer";
    }

    private void SaveDetailsButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item is null) return;
        item.Name = string.IsNullOrWhiteSpace(NameTextBox.Text) ? item.Name : NameTextBox.Text.Trim();
        item.Category = (CategoryEditCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Mod";
        item.Version = string.IsNullOrWhiteSpace(VersionTextBox.Text) ? "1.0" : VersionTextBox.Text.Trim();
        item.Author = string.IsNullOrWhiteSpace(AuthorTextBox.Text) ? "Inconnu" : AuthorTextBox.Text.Trim();
        SaveLibrary();
        _itemsView.Refresh();
        ContentGrid.SelectedItem = item;
    }

    private void UpdateCounters()
    {
        var installed = _items.Count(item => item.IsInstalled);
        if (_currentPage == "library") CountText.Text = $"{_items.Count} ÉLÉMENT{(_items.Count == 1 ? "" : "S")}";
        StatContentText.Text = _items.Count.ToString();
        StatInstalledText.Text = installed.ToString();
        StatCarsText.Text = _cars.Count.ToString();
        StatTracksText.Text = _tracks.Count.ToString();
        StorageText.Text = $"{_items.Count} contenu(s) · {installed} installé(s)";
    }

    private void SaveLibrary()
    {
        try { _library.Save(_items.ToList()); }
        catch (Exception ex) { ShowError("Enregistrement impossible", ex); }
        UpdateCounters();
    }

    private void ShowError(string title, Exception exception)
    {
        MessageBox.Show(this, $"{exception.Message}", title, MessageBoxButton.OK, MessageBoxImage.Error);
    }

    // ============================================================ converter

    private void ConverterBrowseFileButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choisir une archive de voiture Assetto Corsa",
            Filter = "Mods Assetto Corsa (*.zip;*.rar;*.7z)|*.zip;*.rar;*.7z|Tous les fichiers (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) == true) ConverterSourceTextBox.Text = dialog.FileName;
    }

    private void ConverterBrowseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Choisir le dossier d’une voiture Assetto Corsa (celui qui contient ui et data)",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false
        };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) ConverterSourceTextBox.Text = dialog.SelectedPath;
    }

    private async void ConverterAnalyzeButton_Click(object sender, RoutedEventArgs e) => await AnalyzeConverterSourceAsync();

    private async Task AnalyzeConverterSourceAsync()
    {
        var source = ConverterSourceTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(source)) return;

        var analyzeButton = ConverterAnalyzeButton;
        analyzeButton.IsEnabled = false;
        ConverterStatusText.Text = "ANALYSE";
        ConverterProgressBar.Visibility = Visibility.Visible;
        ConverterProgressBar.IsIndeterminate = true;
        ConverterResultPanel.Visibility = Visibility.Collapsed;
        try
        {
            var info = await Task.Run(() => _converter.Analyze(source));
            _converterCar = info;
            _converterAnalyzedSource = source;
            ConverterIdTextBox.Text = info.SuggestedId;
            ConverterNameText.Text = info.Name;
            ConverterMetaText.Text = string.Join(" · ", new[]
            {
                info.Brand,
                string.IsNullOrWhiteSpace(info.CarClass) ? null : info.CarClass,
                string.IsNullOrWhiteSpace(info.Year) ? null : info.Year,
                $"{info.Skins} skin(s)"
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
            ConverterSpecsText.Text = string.Join("   |   ", new[]
            {
                string.IsNullOrWhiteSpace(info.Power) ? null : $"Puissance {info.Power}",
                string.IsNullOrWhiteSpace(info.Weight) ? null : $"Poids {info.Weight}",
                string.IsNullOrWhiteSpace(info.Torque) ? null : $"Couple {info.Torque}",
                info.HasSound ? "Son AC1 inclus" : "Pas de son AC1",
                string.IsNullOrWhiteSpace(info.Author) ? null : $"Auteur : {info.Author}"
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
            ConverterProtectedBadge.Visibility = info.ModelIsProtected ? Visibility.Visible : Visibility.Collapsed;
            ConverterStartButton.IsEnabled = !info.ModelIsProtected;
            ConverterStatusText.Text = info.ModelIsProtected ? "MODÈLE CHIFFRÉ" : "PRÊT À CONVERTIR";
            if (info.ModelIsProtected)
                AppendConverterLog("! Ce modèle .kn5 est chiffré (protection CSP). La conversion est impossible sans une version non protégée.");
        }
        catch (Exception ex)
        {
            _converterCar = null;
            _converterAnalyzedSource = "";
            ConverterStartButton.IsEnabled = false;
            ConverterNameText.Text = "Analyse impossible";
            ConverterMetaText.Text = ex.Message;
            ConverterSpecsText.Text = "";
            ConverterProtectedBadge.Visibility = Visibility.Collapsed;
            ConverterStatusText.Text = "ERREUR";
            AppendConverterLog("! " + ex.Message);
        }
        finally
        {
            analyzeButton.IsEnabled = true;
            ConverterProgressBar.IsIndeterminate = false;
            ConverterProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void ConverterStartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_converterBusy) return;
        var source = ConverterSourceTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(source)) return;
        if (!string.Equals(source, _converterAnalyzedSource, StringComparison.OrdinalIgnoreCase) || _converterCar is null)
        {
            await AnalyzeConverterSourceAsync();
            if (_converterCar is null) return;
            source = _converterAnalyzedSource;
        }

        var modId = ConverterIdTextBox.Text.Trim();
        _converterBusy = true;
        _converterCancellation = new CancellationTokenSource();
        ConverterStartButton.IsEnabled = false;
        ConverterAnalyzeButton.IsEnabled = false;
        ConverterCancelButton.IsEnabled = true;
        ConverterProgressBar.Visibility = Visibility.Visible;
        ConverterProgressBar.IsIndeterminate = true;
        ConverterResultPanel.Visibility = Visibility.Collapsed;
        ConverterStatusText.Text = "CONVERSION";
        ConverterLogTextBox.Clear();
        AppendConverterLog("EvoManager · ACE conversion locale");
        AppendConverterLog($"Source : {source}");

        var progress = new Progress<string>(AppendConverterLog);
        try
        {
            var result = await _converter.ConvertAsync(source, modId, ConverterInstallCheckBox.IsChecked == true,
                DestinationTextBox.Text, progress, _converterCancellation.Token);

            _converterPackagePath = result.PackagePath;
            if (result.Success)
            {
                ConverterStatusText.Text = "TERMINÉ";
                ConverterResultPanel.Background = (Brush)FindResource("SuccessPanelBrush");
                ConverterResultPanel.BorderBrush = (Brush)FindResource("SuccessBorderBrush");
                ConverterResultText.Foreground = (Brush)FindResource("SuccessBrush");
                ConverterResultText.Text = result.Message;
                ConverterOpenFolderButton.Visibility = Visibility.Visible;
                if (!string.IsNullOrWhiteSpace(result.PackagePath))
                    RefreshModCarCatalog();
            }
            else
            {
                ConverterStatusText.Text = "ÉCHEC";
                ConverterResultPanel.Background = (Brush)FindResource("DangerPanelBrush");
                ConverterResultPanel.BorderBrush = (Brush)FindResource("DangerBorderBrush");
                ConverterResultText.Foreground = (Brush)FindResource("AccentBrush");
                ConverterResultText.Text = result.Message;
                ConverterOpenFolderButton.Visibility = !string.IsNullOrWhiteSpace(result.PackagePath) ? Visibility.Visible : Visibility.Collapsed;
            }
            ConverterResultPanel.Visibility = Visibility.Visible;
            UpdateCounters();
        }
        catch (Exception ex)
        {
            ConverterStatusText.Text = "ERREUR";
            ConverterResultText.Foreground = (Brush)FindResource("AccentBrush");
            ConverterResultText.Text = ex.Message;
            ConverterResultPanel.Visibility = Visibility.Visible;
            ConverterOpenFolderButton.Visibility = Visibility.Collapsed;
            AppendConverterLog("! " + ex.Message);
        }
        finally
        {
            _converterBusy = false;
            _converterCancellation?.Dispose();
            _converterCancellation = null;
            ConverterStartButton.IsEnabled = _converterCar is { ModelIsProtected: false };
            ConverterAnalyzeButton.IsEnabled = true;
            ConverterCancelButton.IsEnabled = false;
            ConverterProgressBar.IsIndeterminate = false;
            ConverterProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private void ConverterCancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_converterCancellation is null) return;
        ConverterStatusText.Text = "ANNULATION";
        _converterCancellation.Cancel();
    }

    private void ConverterOpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_converterPackagePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{_converterPackagePath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex) { ShowError("Ouverture du dossier", ex); }
    }

    private void AppendConverterLog(string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        ConverterLogTextBox.AppendText(line + Environment.NewLine);
        ConverterLogTextBox.ScrollToEnd();
    }
}
