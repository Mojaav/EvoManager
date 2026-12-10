using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using EvoManager.Models;
using EvoManager.Services;
using Microsoft.Win32;
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace EvoManager;

public partial class MainWindow : Window
{
    private readonly ContentLibrary _library = new();
    private readonly ObservableCollection<ContentItem> _items = [];
    private readonly ICollectionView _itemsView;
    private ContentItem? SelectedItem => ContentGrid.SelectedItem as ContentItem;

    public MainWindow()
    {
        InitializeComponent();
        _itemsView = CollectionViewSource.GetDefaultView(_items);
        _itemsView.Filter = FilterItem;
        ContentGrid.ItemsSource = _itemsView;
        try
        {
            foreach (var item in _library.Load()) _items.Add(item);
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

    private void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Importer un contenu Assetto Corsa EVO",
            Filter = "Archives ZIP (*.zip)|*.zip",
            Multiselect = true
        };
        if (dialog.ShowDialog(this) != true) return;

        var imported = 0;
        foreach (var file in dialog.FileNames)
        {
            try
            {
                var item = _library.Import(file, Path.GetFileNameWithoutExtension(file), "Mod", "1.0", "Inconnu");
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
            ShowNewFolderButton = true
        };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            DestinationTextBox.Text = dialog.SelectedPath;
            DestinationTextBox.Foreground = (System.Windows.Media.Brush)FindResource("TextBrush");
            UpdateSelection();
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
                SaveLibrary();
                _itemsView.Refresh();
                UpdateSelection();
                MessageBox.Show(this, $"Désinstallation terminée. {removed} fichier(s) supprimé(s), {changed} fichier(s) modifié(s) conservé(s).", "Désinstallation", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { ShowError("Désinstallation impossible", ex); }
            return;
        }

        var destination = DestinationTextBox.Text;
        if (string.IsNullOrWhiteSpace(destination) || destination == "Aucun dossier sélectionné")
        {
            MessageBox.Show(this, "Choisissez d’abord un dossier cible.", "Dossier requis", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var confirm = MessageBox.Show(this, $"Installer « {item.Name} » dans :\n{destination}\n\nLes fichiers existants ne seront jamais remplacés.", "Confirmer l’installation", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;
        try
        {
            var count = _library.Install(item, destination);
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

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e) => _itemsView?.Refresh();
    private void CategoryFilter_SelectionChanged(object sender, SelectionChangedEventArgs e) => _itemsView?.Refresh();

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
        CountText.Text = $"{_items.Count} élément{(_items.Count == 1 ? "" : "s")}";
        var installed = _items.Count(item => item.IsInstalled);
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
}
