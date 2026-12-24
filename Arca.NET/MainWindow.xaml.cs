using Arca.Core.Common;
using Arca.Core.Entities;
using Arca.Core.Interfaces;
using Arca.Core.Security;
using Arca.Core.Services;
using Arca.Infrastructure.Ipc;
using Arca.Infrastructure.Security;
using Arca.NET.Controls;
using Arca.NET.Models;
using Arca.NET.Services;
using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;

namespace Arca.NET;

public partial class MainWindow : Window
{
    private readonly byte[] _derivedKey;
    private readonly IVaultRepository _vaultRepository;
    private readonly IAesGcmService _aesGcmService;
    private readonly IKeyDerivationService _keyDerivationService;
    private EmbeddedSecretServer _secretServer;
    private readonly VaultExportService _exportService = new();
    private readonly AutoBackupService _autoBackupService = new();
    private readonly SettingsService _settingsService = new();

    private ObservableCollection<SecretEntry> _secrets = [];
    private ObservableCollection<ApiKeyEntry> _apiKeys = [];
    private ObservableCollection<FolderItem> _folders = [];
    private ObservableCollection<SecretDisplayItem> _displaySecrets = [];
    private ObservableCollection<ApiKeyTreeNode> _apiKeyTreeNodes = [];
    private bool _isTreeExpanded = true;

    private readonly HashSet<string> _knownFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _apiKeyFlushTimer;
    private volatile bool _apiKeysLastUsedDirty;
    private bool _keyZeroed;
    private CancellationTokenSource? _clipboardClearCts;
    private string? _lastCopiedSecret;
    private SecretEntry? _editingSecret;
    private List<SecretEntry> _transferTargets = [];
    private bool _isCopyTransfer;
    private string? _currentFolderKey; // null = Todos, "" = Sin carpeta, "Nombre" = Carpeta especifica

    public MainWindow(
        byte[] derivedKey,
        IVaultRepository vaultRepository,
        IAesGcmService aesGcmService,
        IKeyDerivationService keyDerivationService)
    {
        InitializeComponent();
        ApplyInitialSettings();
        LocalizationService.LanguageChanged += (_, _) => OnLanguageChanged();

        var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        var versionText = v != null ? $"v{v.Major}.{v.Minor}.{v.Build}" : "";
        txtHeaderVersion.Text = versionText;
        txtStatusVersion.Text = versionText;
        txtAboutVersion.Text = versionText;

        _derivedKey = derivedKey;
        _vaultRepository = vaultRepository;
        _aesGcmService = aesGcmService;
        _keyDerivationService = keyDerivationService;

        var settings = _settingsService.Current;
        _secretServer = CreateSecretServer(settings);

        // Flush periódico de LastUsedAt (evita sobrescribir vault.keys en cada petición SDK)
        _apiKeyFlushTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _apiKeyFlushTimer.Tick += async (_, _) => await FlushDirtyApiKeysAsync();
        _apiKeyFlushTimer.Start();

        Loaded += MainWindow_Loaded;
        StateChanged += MainWindow_StateChanged;
    }

    private EmbeddedSecretServer CreateSecretServer(AppSettings settings)
    {
        var server = new EmbeddedSecretServer(options: new PipeServerOptions
        {
            RequireAuthentication = true, // Fail-Closed estricto siempre
            AllowIisUsers = settings.AllowIisUsersOnPipe,
            AdditionalAllowedAccounts = new List<string>(settings.AdditionalAllowedPipeAccounts ?? []),
            AuditLoggingEnabled = settings.AuditLoggingEnabled,
            AuditRetentionDays = settings.AuditRetentionDays
        });

        server.ApiKeyUsed += OnApiKeyUsed;
        return server;
    }

    private void ReloadSecretServer(AppSettings settings)
    {
        var wasRunning = _secretServer.IsRunning;

        _secretServer.ApiKeyUsed -= OnApiKeyUsed;
        _secretServer.Stop();
        _secretServer.Dispose();

        _secretServer = CreateSecretServer(settings);
        _secretServer.UpdateSecrets(_secrets);
        _secretServer.UpdateApiKeys(_apiKeys);
        _secretServer.RequireAuthentication = true;

        if (wasRunning)
        {
            _secretServer.Start();
        }

        UpdateStatusBar();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        NotificationService.Initialize(notificationsContainer);
        DialogService.Initialize(dialogContainer);

        LoadKnownFolders();
        UpdateActiveFolderTitle();
        await LoadSecretsAsync();
        var apiKeysLoaded = await LoadApiKeysAsync();

        _secretServer.UpdateSecrets(_secrets);
        _secretServer.UpdateApiKeys(_apiKeys);
        _secretServer.RequireAuthentication = true; // Nunca abrir en modo fail-open automáticamente

        if (apiKeysLoaded)
        {
            ApplyEmbeddedServerPolicy(_settingsService.Current);
        }
        else
        {
            NotificationService.ShowError(
                "Error Crítico de Seguridad",
                "No se pudo descifrar vault.keys. El servidor IPC permaneció detenido en modo seguro (Fail-Closed).");
        }

        UpdateStatusBar();
    }

    private void ApplyEmbeddedServerPolicy(AppSettings settings)
    {
        var pauseEmbedded = settings.PauseEmbeddedServerWhenServiceActive &&
                            QueryWindowsServiceState(ArcaConstants.WindowsServiceName) == "RUNNING";

        if (pauseEmbedded)
        {
            if (_secretServer.IsRunning)
                _secretServer.Stop();
        }
        else
        {
            _secretServer.UpdateSecrets(_secrets);
            _secretServer.UpdateApiKeys(_apiKeys);
            _secretServer.RequireAuthentication = true;
            if (!_secretServer.IsRunning)
                _secretServer.Start();
        }
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            if (Application.Current is App app)
            {
                app.MinimizeToTray();
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _apiKeyFlushTimer.Stop();
        _clipboardClearCts?.Cancel();
        _clipboardClearCts?.Dispose();
        _clipboardClearCts = null;
        _lastCopiedSecret = null;

        // Persistir LastUsedAt pendiente antes de limpiar la clave derivada
        if (_apiKeysLastUsedDirty && !_keyZeroed)
        {
            try
            {
                _apiKeysLastUsedDirty = false;
                _vaultRepository.SaveApiKeysAsync(_apiKeys, _derivedKey).GetAwaiter().GetResult();
            }
            catch { }
        }

        _secretServer.Stop();
        _secretServer.Dispose();
        _autoBackupService.Dispose();

        _secrets.Clear();
        _apiKeys.Clear();
        _displaySecrets.Clear();

        if (!_keyZeroed)
        {
            CryptographicOperations.ZeroMemory(_derivedKey);
            _keyZeroed = true;
        }

        base.OnClosed(e);
    }

    private void UpdateStatusBar()
    {
        var serviceRunning = QueryWindowsServiceState(ArcaConstants.WindowsServiceName) == "RUNNING";
        if (_settingsService.Current.PauseEmbeddedServerWhenServiceActive && serviceRunning && !_secretServer.IsRunning)
        {
            txtStatus.Text = LocalizationService.GetString("Service_Status_Running", "🟢 Activo (Sirviendo en arca-vault-service)");
            return;
        }

        var authStatus = _secretServer.RequireAuthentication ? "🔐" : "⚠️";
        var baseStatus = LocalizationService.GetString("Status_VaultActive", "Baúl activo - Servidor SDK listo");
        txtStatus.Text = $"{baseStatus} {authStatus}";

        if (_apiKeys.Count == 0)
        {
            var noKeys = LocalizationService.GetString("Status_NoApiKeys", "(Sin API Keys - Crea una para autorizar apps)");
            txtStatus.Text += $" {noKeys}";
        }
    }

    private void OnApiKeyUsed(object? sender, string keyHash)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            var apiKey = _apiKeys.FirstOrDefault(k => k.KeyHash == keyHash);
            if (apiKey != null)
            {
                var index = _apiKeys.IndexOf(apiKey);
                _apiKeys[index] = apiKey with { LastUsedAt = DateTime.Now };
                _apiKeysLastUsedDirty = true;
            }
        });
    }

    private async Task FlushDirtyApiKeysAsync()
    {
        if (!_apiKeysLastUsedDirty || _keyZeroed)
            return;

        _apiKeysLastUsedDirty = false;
        try
        {
            await _vaultRepository.SaveApiKeysAsync(_apiKeys, _derivedKey);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MainWindow] Deferred API key flush error: {ex.Message}");
        }
    }

    #region Known Folders Persistence

    private string GetFoldersFilePath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dir = Path.Combine(appData, "Arca");
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        return Path.Combine(dir, "folders.json");
    }

    private void LoadKnownFolders()
    {
        try
        {
            var path = GetFoldersFilePath();
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var list = JsonSerializer.Deserialize<List<string>>(json);
                if (list != null)
                {
                    foreach (var f in list.Where(s => !string.IsNullOrWhiteSpace(s)))
                    {
                        _knownFolders.Add(f.Trim());
                    }
                }
            }
        }
        catch { }
    }

    private void SaveKnownFolders()
    {
        try
        {
            var path = GetFoldersFilePath();
            var json = JsonSerializer.Serialize(_knownFolders.ToList());
            File.WriteAllText(path, json);
        }
        catch { }
    }

    #endregion

    #region Secrets & Folders Management

    private async Task LoadSecretsAsync()
    {
        try
        {
            var secrets = await _vaultRepository.LoadSecretsAsync(_derivedKey);
            _secrets = new ObservableCollection<SecretEntry>(secrets);

            foreach (var s in _secrets.Where(x => !string.IsNullOrWhiteSpace(x.Folder)))
            {
                _knownFolders.Add(s.Folder!.Trim());
            }
            SaveKnownFolders();

            _secretServer.UpdateSecrets(_secrets);

            RefreshFolders();
            RefreshList();
            UpdateSecretCount();

            if (Application.Current is App app)
            {
                app.UpdateSecretCount(_secrets.Count);
            }
        }
        catch (Exception ex)
        {
            NotificationService.ShowError("Error", $"Error loading secrets: {ex.Message}");
        }
    }

    private async Task<bool> LoadApiKeysAsync()
    {
        try
        {
            var apiKeys = await _vaultRepository.LoadApiKeysAsync(_derivedKey);
            _apiKeys = new ObservableCollection<ApiKeyEntry>(apiKeys);

            _secretServer.UpdateApiKeys(_apiKeys);
            UpdateStatusBar();
            return true;
        }
        catch (Exception ex)
        {
            NotificationService.ShowError("Error", $"Error loading API keys: {ex.Message}");
            return false;
        }
    }

    private async Task SaveSecretsAsync()
    {
        try
        {
            await _vaultRepository.SaveSecretsAsync(_secrets, _derivedKey);
            _secretServer.UpdateSecrets(_secrets);
            RefreshFolders();
            _autoBackupService.CreateSnapshot();
        }
        catch (Exception ex)
        {
            NotificationService.ShowError("Error", $"Error saving secrets: {ex.Message}");
        }
    }

    private async Task SaveApiKeysAsync()
    {
        try
        {
            await _vaultRepository.SaveApiKeysAsync(_apiKeys, _derivedKey);
            _secretServer.UpdateApiKeys(_apiKeys);
            UpdateStatusBar();
        }
        catch (Exception ex)
        {
            NotificationService.ShowError("Error", $"Error saving API keys: {ex.Message}");
        }
    }

    private void OnLanguageChanged()
    {
        UpdateSecretCount();
        RefreshFolders();
        UpdateActiveFolderTitle();
        RefreshList();
        UpdateStatusBar();
    }

    private void UpdateActiveFolderTitle()
    {
        if (_currentFolderKey == null)
        {
            txtActiveFolderTitle.Text = $"📁 {LocalizationService.GetString("Folder_All", "Todos los secretos")}";
        }
        else if (_currentFolderKey == "")
        {
            txtActiveFolderTitle.Text = $"📂 {LocalizationService.GetString("Folder_NoFolder", "Sin carpeta / Raíz")}";
        }
        else
        {
            txtActiveFolderTitle.Text = $"🗂️ {_currentFolderKey}";
        }
    }

    private void UpdateSecretCount()
    {
        var unit = _secrets.Count == 1 
            ? LocalizationService.GetString("Status_SecretSingular", "secreto")
            : LocalizationService.GetString("Status_SecretPlural", "secretos");
        txtSecretCount.Text = $"{_secrets.Count} {unit}";
    }

    private void RefreshFolders()
    {
        var totalCount = _secrets.Count;
        var unassignedCount = _secrets.Count(s => string.IsNullOrWhiteSpace(s.Folder));

        // Asegurar que todos los folders usados en secretos estan en _knownFolders
        foreach (var s in _secrets.Where(x => !string.IsNullOrWhiteSpace(x.Folder)))
        {
            _knownFolders.Add(s.Folder!.Trim());
        }

        var folderList = _knownFolders.OrderBy(f => f).ToList();

        _folders = new ObservableCollection<FolderItem>
        {
            new FolderItem
            {
                Name = LocalizationService.GetString("Folder_All", "Todos los secretos"),
                FolderKey = null,
                Count = totalCount,
                Icon = "📁",
                IsSpecial = true,
                IsSelected = _currentFolderKey == null
            },
            new FolderItem
            {
                Name = LocalizationService.GetString("Folder_NoFolder", "Sin carpeta / Raíz"),
                FolderKey = "",
                Count = unassignedCount,
                Icon = "📂",
                IsSpecial = true,
                IsSelected = _currentFolderKey == ""
            }
        };

        foreach (var folderName in folderList)
        {
            var count = _secrets.Count(s => string.Equals(s.Folder, folderName, StringComparison.OrdinalIgnoreCase));
            _folders.Add(new FolderItem
            {
                Name = folderName,
                FolderKey = folderName,
                Count = count,
                Icon = "🗂️",
                IsSpecial = false,
                IsSelected = string.Equals(_currentFolderKey, folderName, StringComparison.OrdinalIgnoreCase)
            });
        }

        lstFolders.ItemsSource = _folders;
    }

    private void FolderItem_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FolderItem item })
        {
            _currentFolderKey = item.FolderKey;

            foreach (var f in _folders)
            {
                f.IsSelected = f == item;
            }

            UpdateActiveFolderTitle();
            RefreshList();
        }
    }

    private async void DeleteFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: FolderItem folder } && !folder.IsSpecial && folder.FolderKey != null)
        {
            var secretsInFolder = _secrets.Where(s => string.Equals(s.Folder, folder.FolderKey, StringComparison.OrdinalIgnoreCase)).ToList();

            if (secretsInFolder.Count > 0)
            {
                var confirmed = await DialogService.ConfirmDangerousAsync(
                    "Eliminar Carpeta",
                    $"La carpeta '{folder.Name}' contiene {secretsInFolder.Count} secreto(s).\n\n¿Deseas eliminar la carpeta y mover sus secretos a 'Sin carpeta'?",
                    "Mover a Raíz y Eliminar",
                    "Cancelar");

                if (!confirmed) return;

                foreach (var s in secretsInFolder)
                {
                    var idx = _secrets.IndexOf(s);
                    _secrets[idx] = s with { Folder = null, ModifiedAt = DateTime.Now };
                }
                await SaveSecretsAsync();
            }

            _knownFolders.Remove(folder.FolderKey);
            SaveKnownFolders();

            if (string.Equals(_currentFolderKey, folder.FolderKey, StringComparison.OrdinalIgnoreCase))
            {
                _currentFolderKey = null;
                UpdateActiveFolderTitle();
            }

            RefreshFolders();
            RefreshList();
            NotificationService.ShowSuccess("Carpeta Eliminada", $"La carpeta '{folder.Name}' ha sido eliminada.", 2);
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshList();
    }

    private void RefreshList()
    {
        var query = txtSearch.Text?.Trim() ?? "";

        IEnumerable<SecretEntry> filtered = _secrets;

        if (_currentFolderKey == "")
        {
            filtered = filtered.Where(s => string.IsNullOrWhiteSpace(s.Folder));
        }
        else if (!string.IsNullOrEmpty(_currentFolderKey))
        {
            filtered = filtered.Where(s => string.Equals(s.Folder, _currentFolderKey, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrEmpty(query))
        {
            filtered = filtered.Where(s =>
                s.Key.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (s.Folder != null && s.Folder.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                (s.Description != null && s.Description.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                s.Value.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        var list = filtered.Select(s => new SecretDisplayItem(s)).ToList();
        _displaySecrets = new ObservableCollection<SecretDisplayItem>(list);
        lstSecrets.ItemsSource = _displaySecrets;

        var unit = _displaySecrets.Count == 1
            ? LocalizationService.GetString("Status_SecretSingular", "secreto")
            : LocalizationService.GetString("Status_SecretPlural", "secretos");
        txtActiveFolderSubtitle.Text = $"({_displaySecrets.Count} {unit})";
        UpdateBulkSelectionUi();

        // Mostrar estado vacio si aplica
        if (_displaySecrets.Count == 0 && !string.IsNullOrEmpty(_currentFolderKey))
        {
            pnlEmptyFolderState.Visibility = Visibility.Visible;
            scrollSecretsList.Visibility = Visibility.Collapsed;
        }
        else
        {
            pnlEmptyFolderState.Visibility = Visibility.Collapsed;
            scrollSecretsList.Visibility = Visibility.Visible;
        }
    }

    private void ToggleRevealSecretButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SecretDisplayItem item })
        {
            item.IsRevealed = !item.IsRevealed;
        }
    }

    private void AddFolderButton_Click(object sender, RoutedEventArgs e)
    {
        txtNewFolderName.Text = "";
        pnlFolderDialog.Visibility = Visibility.Visible;
        txtNewFolderName.Focus();
    }

    private void CancelFolderDialog_Click(object sender, RoutedEventArgs e)
    {
        pnlFolderDialog.Visibility = Visibility.Collapsed;
    }

    private void ConfirmAddFolder_Click(object sender, RoutedEventArgs e)
    {
        var folderName = txtNewFolderName.Text.Trim();
        if (string.IsNullOrWhiteSpace(folderName))
        {
            NotificationService.ShowWarning("Validación", "Ingresa un nombre para la carpeta.");
            return;
        }

        pnlFolderDialog.Visibility = Visibility.Collapsed;

        // Registrar la carpeta de forma independiente
        _knownFolders.Add(folderName);
        SaveKnownFolders();

        // Seleccionar la nueva carpeta inmediatamente
        _currentFolderKey = folderName;
        txtActiveFolderTitle.Text = $"🗂️ {folderName}";

        RefreshFolders();
        RefreshList();

        NotificationService.ShowSuccess("Carpeta Creada", $"Carpeta '{folderName}' creada. Puedes agregarle secretos cuando desees.", 3);
    }

    private void AddSecretToCurrentFolder_Click(object sender, RoutedEventArgs e)
    {
        AddSecretButton_Click(sender, e);
    }

    private void PopulateFolderComboBox(System.Windows.Controls.ComboBox comboBox, string? selectedFolder)
    {
        var existingFolders = _knownFolders
            .OrderBy(f => f)
            .ToList();

        comboBox.ItemsSource = existingFolders;
        comboBox.Text = selectedFolder ?? "";
    }

    private void AddSecretButton_Click(object sender, RoutedEventArgs e)
    {
        _editingSecret = null;
        txtDialogTitle.Text = LocalizationService.GetString("Dialog_AddSecret_Title", "Agregar Secreto");
        txtSecretKey.Text = "";
        txtSecretValue.Text = "";
        txtSecretDescription.Text = "";
        cmbSecretEnvironment.SelectedIndex = 0;
        txtDialogError.Visibility = Visibility.Collapsed;

        var defaultFolder = !string.IsNullOrEmpty(_currentFolderKey) ? _currentFolderKey : "";
        PopulateFolderComboBox(cmbSecretFolder, defaultFolder);

        pnlDialog.Visibility = Visibility.Visible;
        txtSecretKey.Focus();
    }

    private void EditSecretButton_Click(object sender, RoutedEventArgs e)
    {
        SecretEntry? target = null;

        if (sender is Button { Tag: SecretDisplayItem item })
            target = item.Secret;
        else if (sender is Button { Tag: SecretEntry entry })
            target = entry;

        if (target != null)
        {
            _editingSecret = target;
            txtDialogTitle.Text = LocalizationService.GetString("Dialog_EditSecret_Title", "Editar Secreto");
            txtSecretKey.Text = target.Key;
            txtSecretValue.Text = target.Value;
            txtSecretDescription.Text = target.Description ?? "";
            txtDialogError.Visibility = Visibility.Collapsed;

            PopulateFolderComboBox(cmbSecretFolder, target.Folder);

            if (string.IsNullOrWhiteSpace(target.Environment))
            {
                cmbSecretEnvironment.SelectedIndex = 0;
            }
            else
            {
                var envItem = cmbSecretEnvironment.Items.Cast<ComboBoxItem>()
                    .FirstOrDefault(i => string.Equals(i.Content?.ToString(), target.Environment, StringComparison.OrdinalIgnoreCase));
                if (envItem != null)
                    cmbSecretEnvironment.SelectedItem = envItem;
                else
                    cmbSecretEnvironment.SelectedIndex = 0;
            }

            pnlDialog.Visibility = Visibility.Visible;
            txtSecretKey.Focus();
        }
    }

    #region Quick Move / Copy Secret Feature (Single & Bulk)

    private void UpdateBulkSelectionUi()
    {
        var selectedCount = _displaySecrets.Count(s => s.IsSelected);
        var totalVisible = _displaySecrets.Count;

        if (chkSelectAllSecrets != null)
        {
            chkSelectAllSecrets.IsChecked = totalVisible > 0 && selectedCount == totalVisible;
            chkSelectAllSecrets.IsEnabled = totalVisible > 0;
        }

        if (pnlBulkActions != null)
        {
            pnlBulkActions.Visibility = selectedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            txtBulkSelectedCount.Text = selectedCount == 1
                ? LocalizationService.GetString("Bulk_Selected_Singular", "1 seleccionado")
                : string.Format(LocalizationService.GetString("Bulk_Selected_Plural", "{0} seleccionados"), selectedCount);
        }
    }

    private void SelectAllSecretsCheckBox_Click(object sender, RoutedEventArgs e)
    {
        var selectAll = chkSelectAllSecrets.IsChecked == true;
        foreach (var item in _displaySecrets)
        {
            item.IsSelected = selectAll;
        }
        UpdateBulkSelectionUi();
    }

    private void SecretSelectionCheckBox_Click(object sender, RoutedEventArgs e)
    {
        UpdateBulkSelectionUi();
    }

    private void ClearSecretSelectionButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _displaySecrets)
        {
            item.IsSelected = false;
        }
        UpdateBulkSelectionUi();
    }

    private void BulkCopySecretsButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = _displaySecrets.Where(s => s.IsSelected).Select(s => s.Secret).ToList();
        if (selected.Count == 0) return;
        OpenTransferDialog(selected, isCopy: true);
    }

    private void BulkMoveSecretsButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = _displaySecrets.Where(s => s.IsSelected).Select(s => s.Secret).ToList();
        if (selected.Count == 0) return;
        OpenTransferDialog(selected, isCopy: false);
    }

    private void QuickCopySecretButton_Click(object sender, RoutedEventArgs e)
    {
        SecretEntry? target = null;

        if (sender is Button { Tag: SecretDisplayItem item })
            target = item.Secret;
        else if (sender is Button { Tag: SecretEntry entry })
            target = entry;

        if (target != null)
        {
            OpenTransferDialog([target], isCopy: true);
        }
    }

    private void QuickMoveSecretButton_Click(object sender, RoutedEventArgs e)
    {
        SecretEntry? target = null;

        if (sender is Button { Tag: SecretDisplayItem item })
            target = item.Secret;
        else if (sender is Button { Tag: SecretEntry entry })
            target = entry;

        if (target != null)
        {
            OpenTransferDialog([target], isCopy: false);
        }
    }

    private void OpenTransferDialog(List<SecretEntry> targets, bool isCopy)
    {
        _transferTargets = targets;
        _isCopyTransfer = isCopy;
        chkOverwriteTargetOnTransfer.IsChecked = false;

        var isSingle = targets.Count == 1;
        if (isCopy)
        {
            txtMoveDialogTitle.Text = isSingle
                ? LocalizationService.GetString("Transfer_Title_CopySingle", "📑 Copiar Secreto a otra Carpeta")
                : string.Format(LocalizationService.GetString("Transfer_Title_CopyBulk", "📑 Copiar {0} Secretos a otra Carpeta"), targets.Count);
            btnConfirmTransfer.Content = isSingle
                ? LocalizationService.GetString("Transfer_Btn_CopySingle", "Copiar Secreto")
                : string.Format(LocalizationService.GetString("Transfer_Btn_CopyBulk", "Copiar ({0})"), targets.Count);
            txtMoveInfoNote.Text = LocalizationService.GetString("Transfer_Note_Copy",
                "ℹ️ Nota: El secreto original permanece intacto. Las copias en la carpeta destino heredarán los permisos de las API Keys autorizadas para dicha carpeta.");
        }
        else
        {
            txtMoveDialogTitle.Text = isSingle
                ? LocalizationService.GetString("Transfer_Title_MoveSingle", "📁 Mover Secreto a otra Carpeta")
                : string.Format(LocalizationService.GetString("Transfer_Title_MoveBulk", "📁 Mover {0} Secretos a otra Carpeta"), targets.Count);
            btnConfirmTransfer.Content = isSingle
                ? LocalizationService.GetString("Transfer_Btn_MoveSingle", "Mover Secreto")
                : string.Format(LocalizationService.GetString("Transfer_Btn_MoveBulk", "Mover ({0})"), targets.Count);
            txtMoveInfoNote.Text = LocalizationService.GetString("Transfer_Note_Move",
                "ℹ️ Nota: Si algún secreto tiene API Keys vinculadas por clave individual, sus permisos se actualizarán automáticamente a la nueva ruta.");
        }

        if (isSingle)
        {
            var single = targets[0];
            var currentFolderLabel = single.Folder ?? LocalizationService.GetString("Folder_NoFolder", "Sin carpeta / Raíz");
            txtMoveSecretName.Text = string.Format(
                LocalizationService.GetString("Transfer_SecretSummary", "Secreto: {0} (Actual: {1})"),
                single.Key,
                currentFolderLabel);
            PopulateFolderComboBox(cmbMoveTargetFolder, single.Folder);

            if (isCopy)
            {
                txtCopyTargetKey.Text = single.Key;
                pnlCopyNewKey.Visibility = Visibility.Visible;
            }
            else
            {
                txtCopyTargetKey.Text = "";
                pnlCopyNewKey.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            var preview = string.Join(", ", targets.Take(3).Select(s => s.Key));
            var more = targets.Count > 3
                ? string.Format(LocalizationService.GetString("Transfer_MoreSuffix", " (+{0} más)"), targets.Count - 3)
                : "";
            txtMoveSecretName.Text = string.Format(
                LocalizationService.GetString("Transfer_BulkSummary", "Secretos seleccionados ({0}): {1}"),
                targets.Count,
                preview + more);
            PopulateFolderComboBox(cmbMoveTargetFolder, null);
            txtCopyTargetKey.Text = "";
            pnlCopyNewKey.Visibility = Visibility.Collapsed;
        }

        pnlMoveDialog.Visibility = Visibility.Visible;
    }

    private void CancelMoveDialog_Click(object sender, RoutedEventArgs e)
    {
        pnlMoveDialog.Visibility = Visibility.Collapsed;
        _transferTargets = [];
    }

    private async void ConfirmMoveSecret_Click(object sender, RoutedEventArgs e)
    {
        if (_transferTargets.Count == 0) return;

        var targetFolder = cmbMoveTargetFolder.Text?.Trim();
        if (string.IsNullOrWhiteSpace(targetFolder)) targetFolder = null;

        var overwrite = chkOverwriteTargetOnTransfer.IsChecked == true;
        var isSingleCopy = _isCopyTransfer && _transferTargets.Count == 1;
        string? customKey = null;

        if (isSingleCopy)
        {
            customKey = txtCopyTargetKey.Text?.Trim();
            if (string.IsNullOrWhiteSpace(customKey))
            {
                NotificationService.ShowWarning("Validación", "La clave del secreto en destino no puede estar vacía.");
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(targetFolder))
        {
            _knownFolders.Add(targetFolder);
            SaveKnownFolders();
        }

        int processed = 0;
        int overwritten = 0;
        int skipped = 0;
        bool apiKeysModified = false;

        foreach (var source in _transferTargets.ToList())
        {
            var targetKey = isSingleCopy ? customKey! : source.Key;
            var sameLocationAndKey =
                string.Equals(source.Folder, targetFolder, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(source.Key, targetKey, StringComparison.OrdinalIgnoreCase);

            if (sameLocationAndKey)
            {
                skipped++;
                continue;
            }

            var existingCollision = _secrets.FirstOrDefault(s =>
                s.Id != source.Id &&
                string.Equals(s.Folder, targetFolder, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(s.Key, targetKey, StringComparison.OrdinalIgnoreCase));

            if (_isCopyTransfer)
            {
                if (existingCollision != null)
                {
                    if (!overwrite)
                    {
                        skipped++;
                        continue;
                    }

                    var idx = _secrets.IndexOf(existingCollision);
                    _secrets[idx] = existingCollision with
                    {
                        Value = source.Value,
                        Description = source.Description,
                        Environment = source.Environment,
                        Tags = source.Tags != null ? new List<string>(source.Tags) : null,
                        ModifiedAt = DateTime.Now
                    };
                    overwritten++;
                    processed++;
                }
                else
                {
                    var copy = new SecretEntry(
                        Guid.NewGuid(),
                        targetKey,
                        source.Value,
                        targetFolder,
                        source.Description,
                        source.Environment,
                        source.Tags != null ? new List<string>(source.Tags) : null,
                        DateTime.Now,
                        null);
                    _secrets.Add(copy);
                    processed++;
                }
            }
            else
            {
                // Modo Mover
                var oldFullKey = source.FullKey;
                var newFullKey = string.IsNullOrWhiteSpace(targetFolder) ? targetKey : $"{targetFolder}:{targetKey}";

                if (existingCollision != null)
                {
                    if (!overwrite)
                    {
                        skipped++;
                        continue;
                    }

                    var targetIdx = _secrets.IndexOf(existingCollision);
                    _secrets[targetIdx] = existingCollision with
                    {
                        Value = source.Value,
                        Description = source.Description,
                        Environment = source.Environment,
                        Tags = source.Tags != null ? new List<string>(source.Tags) : null,
                        ModifiedAt = DateTime.Now
                    };
                    _secrets.Remove(source);
                    overwritten++;
                    processed++;
                }
                else
                {
                    var srcIdx = _secrets.IndexOf(source);
                    if (srcIdx < 0) continue;

                    _secrets[srcIdx] = source with
                    {
                        Folder = targetFolder,
                        ModifiedAt = DateTime.Now
                    };
                    processed++;
                }

                // Sincronizar API Keys vinculadas por clave individual
                foreach (var key in _apiKeys)
                {
                    var allowed = key.Permissions.AllowedSecrets;
                    if (allowed != null &&
                        (allowed.Contains(oldFullKey, StringComparer.OrdinalIgnoreCase) ||
                         (string.IsNullOrWhiteSpace(source.Folder) && allowed.Contains(source.Key, StringComparer.OrdinalIgnoreCase))))
                    {
                        allowed.RemoveAll(k =>
                            k.Equals(oldFullKey, StringComparison.OrdinalIgnoreCase) ||
                            (string.IsNullOrWhiteSpace(source.Folder) && k.Equals(source.Key, StringComparison.OrdinalIgnoreCase)));

                        if (!allowed.Contains(newFullKey, StringComparer.OrdinalIgnoreCase))
                        {
                            allowed.Add(newFullKey);
                        }
                        apiKeysModified = true;
                    }
                }
            }
        }

        if (processed > 0)
        {
            await SaveSecretsAsync();
            if (apiKeysModified)
            {
                await SaveApiKeysAsync();
            }

            UpdateSecretCount();
            if (Application.Current is App app)
            {
                app.UpdateSecretCount(_secrets.Count);
            }
        }

        pnlMoveDialog.Visibility = Visibility.Collapsed;
        _transferTargets = [];

        RefreshFolders();
        RefreshList();

        var folderLabel = targetFolder ?? "Sin carpeta / Raíz";
        var actionTitle = _isCopyTransfer ? "Secretos Copiados" : "Secretos Movidos";
        var verb = _isCopyTransfer ? "copiado(s)" : "movido(s)";

        if (processed == 0)
        {
            NotificationService.ShowWarning(actionTitle,
                $"No se realizaron cambios ({skipped} omitido(s) por existir ya en '{folderLabel}').", 4);
        }
        else
        {
            var details = $"{processed} secreto(s) {verb} a '{folderLabel}'.";
            if (overwritten > 0) details += $" {overwritten} sobrescrito(s).";
            if (skipped > 0) details += $" {skipped} omitido(s).";
            NotificationService.ShowSuccess(actionTitle, details, 4);
        }
    }

    #endregion

    private async void DeleteSecretButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Guid id })
        {
            var secret = _secrets.FirstOrDefault(s => s.Id == id);
            if (secret is null) return;

            var confirmed = await DialogService.ConfirmDangerousAsync(
                "Eliminar Secreto",
                $"¿Estás seguro de eliminar el secreto '{secret.Key}'?\n\nEsta acción no se puede deshacer.",
                "Eliminar",
                "Cancelar");

            if (confirmed)
            {
                _secrets.Remove(secret);
                await SaveSecretsAsync();
                UpdateSecretCount();
                RefreshFolders();
                RefreshList();

                NotificationService.ShowSuccess("Eliminado", $"Secreto '{secret.Key}' eliminado correctamente.", 3);
            }
        }
    }

    private void CopyValueButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            CopySensitiveToClipboard(value, "Valor copiado al portapapeles (se limpiará automáticamente).");
        }
    }

    private void CopySensitiveToClipboard(string value, string message)
    {
        try
        {
            var dataObject = new System.Windows.DataObject();
            dataObject.SetText(value);
            // Excluir del historial del portapapeles de Windows (Win+V) y de la sincronización en la nube
            dataObject.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(BitConverter.GetBytes(1)));
            dataObject.SetData("CanIncludeInClipboardHistory", new MemoryStream(BitConverter.GetBytes(0)));
            dataObject.SetData("CanUploadToCloudClipboard", new MemoryStream(BitConverter.GetBytes(0)));

            Clipboard.SetDataObject(dataObject, copy: true);
            _lastCopiedSecret = value;

            NotificationService.ShowSuccess("Copiado", message, 2);

            var clearSeconds = _settingsService.Current.ClipboardClearSeconds;
            if (clearSeconds > 0)
            {
                _clipboardClearCts?.Cancel();
                _clipboardClearCts?.Dispose();
                _clipboardClearCts = new CancellationTokenSource();
                var token = _clipboardClearCts.Token;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(clearSeconds), token);
                        await Dispatcher.InvokeAsync(() =>
                        {
                            try
                            {
                                if (Clipboard.ContainsText() && Clipboard.GetText() == _lastCopiedSecret)
                                {
                                    Clipboard.Clear();
                                }
                            }
                            catch { }
                            _lastCopiedSecret = null;
                        });
                    }
                    catch (TaskCanceledException) { }
                });
            }
        }
        catch (Exception ex)
        {
            NotificationService.ShowError("Error", $"No se pudo copiar al portapapeles: {ex.Message}");
        }
    }

    private void CancelDialogButton_Click(object sender, RoutedEventArgs e)
    {
        pnlDialog.Visibility = Visibility.Collapsed;
        _editingSecret = null;
    }

    private void QuickTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string template })
        {
            if (string.IsNullOrWhiteSpace(txtSecretKey.Text) || !txtSecretKey.Text.Contains(':'))
            {
                txtSecretKey.Text = template;
                txtSecretKey.CaretIndex = txtSecretKey.Text.Length;
            }
            else
            {
                var suffix = txtSecretKey.Text.Split(':').Last();
                txtSecretKey.Text = template + suffix;
                txtSecretKey.CaretIndex = txtSecretKey.Text.Length;
            }
            txtSecretKey.Focus();
        }
    }

    private void GeneratePassword_Click(object sender, RoutedEventArgs e)
    {
        const string validChars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%&*+=-";
        var sb = new StringBuilder(24);
        for (int i = 0; i < 24; i++)
        {
            sb.Append(validChars[RandomNumberGenerator.GetInt32(validChars.Length)]);
        }
        txtSecretValue.Text = sb.ToString();
        NotificationService.ShowSuccess("Generado", "Contraseña segura generada.", 2);
    }

    private void GenerateAesKey_Click(object sender, RoutedEventArgs e)
    {
        var keyBytes = RandomNumberGenerator.GetBytes(32);
        txtSecretValue.Text = Convert.ToBase64String(keyBytes);
        NotificationService.ShowSuccess("Generado", "Llave AES-256 (Base64) generada.", 2);
    }

    private async void SaveSecretButton_Click(object sender, RoutedEventArgs e)
    {
        var key = txtSecretKey.Text.Trim();
        var value = txtSecretValue.Text;
        var folder = cmbSecretFolder.Text?.Trim();
        if (string.IsNullOrWhiteSpace(folder)) folder = null;

        var description = txtSecretDescription.Text.Trim();
        var selectedEnvItem = cmbSecretEnvironment.SelectedItem as ComboBoxItem;
        var environment = cmbSecretEnvironment.SelectedIndex > 0 && selectedEnvItem != null
            ? selectedEnvItem.Content?.ToString()
            : null;

        if (string.IsNullOrWhiteSpace(key))
        {
            txtDialogError.Text = "La clave del secreto es requerida.";
            txtDialogError.Visibility = Visibility.Visible;
            return;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            txtDialogError.Text = "El valor del secreto es requerido.";
            txtDialogError.Visibility = Visibility.Visible;
            return;
        }

        var existingKey = _secrets.FirstOrDefault(s =>
            s.Key.Equals(key, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(s.Folder, folder, StringComparison.OrdinalIgnoreCase) &&
            s.Id != _editingSecret?.Id);

        if (existingKey is not null)
        {
            txtDialogError.Text = "Ya existe un secreto con esta clave en esta carpeta/proyecto.";
            txtDialogError.Visibility = Visibility.Visible;
            return;
        }

        if (!string.IsNullOrWhiteSpace(folder))
        {
            _knownFolders.Add(folder);
            SaveKnownFolders();
        }

        if (_editingSecret is not null)
        {
            var oldFullKey = _editingSecret.FullKey;
            var index = _secrets.IndexOf(_secrets.First(s => s.Id == _editingSecret.Id));
            var updated = _editingSecret with
            {
                Key = key,
                Value = value,
                Folder = folder,
                Environment = environment,
                Description = string.IsNullOrWhiteSpace(description) ? null : description,
                ModifiedAt = DateTime.Now
            };
            _secrets[index] = updated;

            // Si cambio de carpeta, sincronizar API Keys
            if (!string.Equals(oldFullKey, updated.FullKey, StringComparison.OrdinalIgnoreCase))
            {
                var apiKeysModified = false;
                foreach (var k in _apiKeys)
                {
                    if (k.Permissions.AllowedSecrets.Contains(oldFullKey, StringComparer.OrdinalIgnoreCase))
                    {
                        k.Permissions.AllowedSecrets.RemoveAll(x => x.Equals(oldFullKey, StringComparison.OrdinalIgnoreCase));
                        k.Permissions.AllowedSecrets.Add(updated.FullKey);
                        apiKeysModified = true;
                    }
                }
                if (apiKeysModified) await SaveApiKeysAsync();
            }
        }
        else
        {
            var newSecret = new SecretEntry(
                Guid.NewGuid(),
                key,
                value,
                folder,
                string.IsNullOrWhiteSpace(description) ? null : description,
                environment,
                null,
                DateTime.Now,
                null);

            _secrets.Add(newSecret);
        }

        await SaveSecretsAsync();
        UpdateSecretCount();
        RefreshFolders();
        RefreshList();

        pnlDialog.Visibility = Visibility.Collapsed;
        _editingSecret = null;
    }

    #endregion

    #region API Keys Management

    private void ApiKeysButton_Click(object sender, RoutedEventArgs e)
    {
        BuildApiKeyTree();
        lstApiKeys.ItemsSource = _apiKeys;
        pnlGeneratedKey.Visibility = Visibility.Collapsed;
        txtNewKeyName.Text = "";
        txtSecretFilter.Text = "";
        txtAllowedWindowsUsers.Text = "";
        rbFullAccess.IsChecked = true;
        chkCanList.IsChecked = true;
        pnlSecretsSelection.Visibility = Visibility.Collapsed;
        pnlApiKeys.Visibility = Visibility.Visible;
    }

    private void BuildApiKeyTree()
    {
        _apiKeyTreeNodes = new ObservableCollection<ApiKeyTreeNode>();

        // 1. Folders
        var folderNames = _knownFolders.OrderBy(f => f).ToList();
        foreach (var folder in folderNames)
        {
            var secretsInFolder = _secrets
                .Where(s => string.Equals(s.Folder, folder, StringComparison.OrdinalIgnoreCase))
                .OrderBy(s => s.Key)
                .ToList();

            var folderNode = new ApiKeyTreeNode
            {
                Name = folder,
                DisplayText = $"{folder} ({secretsInFolder.Count} secreto{(secretsInFolder.Count == 1 ? "" : "s")})",
                Icon = "🗂️",
                IsFolder = true,
                FolderName = folder,
                IsSelected = false,
                IsExpanded = true
            };

            foreach (var s in secretsInFolder)
            {
                var secretNode = new ApiKeyTreeNode
                {
                    Name = s.Key,
                    DisplayText = s.Key + (string.IsNullOrEmpty(s.Environment) ? "" : $" [{s.Environment}]"),
                    FullKey = s.FullKey,
                    Icon = "🔑",
                    IsFolder = false,
                    FolderName = folder,
                    Parent = folderNode,
                    IsSelected = false
                };
                folderNode.Children.Add(secretNode);
            }

            _apiKeyTreeNodes.Add(folderNode);
        }

        // 2. Root secrets (without folder)
        var rootSecrets = _secrets
            .Where(s => string.IsNullOrEmpty(s.Folder))
            .OrderBy(s => s.Key)
            .ToList();

        if (rootSecrets.Count > 0)
        {
            var rootFolderNode = new ApiKeyTreeNode
            {
                Name = "(Sin Carpeta)",
                DisplayText = $"Sin Carpeta ({rootSecrets.Count} secreto{(rootSecrets.Count == 1 ? "" : "s")})",
                Icon = "📂",
                IsFolder = true,
                FolderName = null,
                IsSelected = false,
                IsExpanded = true
            };

            foreach (var s in rootSecrets)
            {
                var secretNode = new ApiKeyTreeNode
                {
                    Name = s.Key,
                    DisplayText = s.Key + (string.IsNullOrEmpty(s.Environment) ? "" : $" [{s.Environment}]"),
                    FullKey = s.FullKey,
                    Icon = "🔑",
                    IsFolder = false,
                    FolderName = null,
                    Parent = rootFolderNode,
                    IsSelected = false
                };
                rootFolderNode.Children.Add(secretNode);
            }

            _apiKeyTreeNodes.Add(rootFolderNode);
        }

        tvApiKeyPermissions.ItemsSource = _apiKeyTreeNodes;
    }

    private void AccessLevel_Changed(object sender, RoutedEventArgs e)
    {
        if (pnlSecretsSelection == null) return;

        pnlSecretsSelection.Visibility = rbRestrictedAccess.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SecretTreeFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        var filter = txtSecretFilter.Text.Trim();
        foreach (var node in _apiKeyTreeNodes)
        {
            node.ApplyFilter(filter);
        }
    }

    private void SelectAllTreeSecrets_Click(object sender, RoutedEventArgs e)
    {
        foreach (var node in _apiKeyTreeNodes)
        {
            node.SetIsSelected(true, updateChildren: true, updateParent: false);
        }
    }

    private void SelectNoTreeSecrets_Click(object sender, RoutedEventArgs e)
    {
        foreach (var node in _apiKeyTreeNodes)
        {
            node.SetIsSelected(false, updateChildren: true, updateParent: false);
        }
    }

    private void ToggleExpandTree_Click(object sender, RoutedEventArgs e)
    {
        _isTreeExpanded = !_isTreeExpanded;
        SetTreeExpanded(_apiKeyTreeNodes, _isTreeExpanded);
    }

    private void SetTreeExpanded(IEnumerable<ApiKeyTreeNode> nodes, bool expanded)
    {
        foreach (var node in nodes)
        {
            node.IsExpanded = expanded;
            if (node.Children.Count > 0)
            {
                SetTreeExpanded(node.Children, expanded);
            }
        }
    }

    private void ViewApiKeyPermissions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Guid id })
        {
            var apiKey = _apiKeys.FirstOrDefault(k => k.Id == id);
            if (apiKey == null) return;

            var permissions = apiKey.Permissions;
            var windowsAccounts = permissions.AllowedWindowsUsers is { Count: > 0 }
                ? string.Join(", ", permissions.AllowedWindowsUsers)
                : "(cualquier cuenta autorizada en el pipe)";

            string message;

            if (permissions.Level == AccessLevel.Full)
            {
                message = $"Nivel: Acceso Total\nCuentas Windows/IIS: {windowsAccounts}\n\nPuede acceder a TODOS los secretos y proyectos del baúl.";
                NotificationService.ShowInfo($"API Key: {apiKey.Name}", message, 8);
            }
            else
            {
                var prefixes = permissions.AllowedPrefixes.Count > 0
                    ? string.Join(", ", permissions.AllowedPrefixes)
                    : "(ninguno)";

                var secretsCount = permissions.AllowedSecrets.Count;
                var secretsList = secretsCount > 0
                    ? string.Join(", ", permissions.AllowedSecrets.Take(6)) + (secretsCount > 6 ? $" (+{secretsCount - 6} más)" : "")
                    : "(ninguno)";

                message = $"Nivel: Restringido\nCarpetas/Proyectos: {prefixes}\nSecretos Individuales ({secretsCount}): {secretsList}\nCuentas Windows/IIS: {windowsAccounts}\nListar: {(permissions.CanList ? "Sí" : "No")}";
                NotificationService.ShowInfo($"API Key: {apiKey.Name}", message, 10);
            }
        }
    }

    private async void GenerateApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        var name = txtNewKeyName.Text.Trim();

        if (string.IsNullOrWhiteSpace(name))
        {
            NotificationService.ShowWarning("Validación", "Ingresa un nombre para la API Key.");
            return;
        }

        AccessLevel accessLevel;
        var allowedSecrets = new List<string>();
        var allowedPrefixes = new List<string>();
        var canList = chkCanList.IsChecked == true;

        if (rbFullAccess.IsChecked == true)
        {
            accessLevel = AccessLevel.Full;
            canList = true;
        }
        else
        {
            accessLevel = AccessLevel.Restricted;

            foreach (var rootNode in _apiKeyTreeNodes)
            {
                rootNode.CollectSelectedKeys(allowedSecrets, allowedPrefixes);
            }

            if (allowedPrefixes.Count == 0 && allowedSecrets.Count == 0)
            {
                NotificationService.ShowWarning("Validación", "Selecciona al menos una Carpeta/Proyecto o un Secreto en el árbol.");
                return;
            }
        }

        var allowedWindowsUsers = ParseAccountList(txtAllowedWindowsUsers.Text);

        var (rawApiKey, keyHash) = ApiKeyService.GenerateApiKey();
        var permissions = new ApiKeyPermissions(
            accessLevel,
            allowedSecrets.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            allowedPrefixes.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            canList,
            allowedWindowsUsers.Count > 0 ? allowedWindowsUsers : null);

        var newApiKey = new ApiKeyEntry(
            Guid.NewGuid(),
            name,
            keyHash,
            null,
            DateTime.Now,
            null,
            true,
            permissions);

        _apiKeys.Add(newApiKey);
        await SaveApiKeysAsync();

        txtGeneratedKey.Text = rawApiKey;
        pnlGeneratedKey.Visibility = Visibility.Visible;

        txtNewKeyName.Text = "";
        txtAllowedWindowsUsers.Text = "";
        rbFullAccess.IsChecked = true;

        NotificationService.ShowSuccess("API Key Generada", $"API Key '{name}' creada con éxito.", 4);
    }

    private async void DeleteApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Guid id })
        {
            var apiKey = _apiKeys.FirstOrDefault(k => k.Id == id);
            if (apiKey == null) return;

            var confirmed = await DialogService.ConfirmDangerousAsync(
                "Revocar API Key",
                $"¿Revocar la API Key '{apiKey.Name}'?\n\nLas aplicaciones que usen esta clave perderán acceso inmediatamente.",
                "Revocar",
                "Cancelar");

            if (confirmed)
            {
                _apiKeys.Remove(apiKey);
                await SaveApiKeysAsync();

                NotificationService.ShowSuccess("Revocada", $"API Key '{apiKey.Name}' ha sido revocada.", 3);
            }
        }
    }

    private void CopyApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(txtGeneratedKey.Text))
        {
            CopySensitiveToClipboard(txtGeneratedKey.Text, "API Key copiada al portapapeles (se limpiará automáticamente).");
        }
    }

    private void CloseApiKeysButton_Click(object sender, RoutedEventArgs e)
    {
        pnlApiKeys.Visibility = Visibility.Collapsed;
        txtGeneratedKey.Text = "";
        pnlGeneratedKey.Visibility = Visibility.Collapsed;
    }

    #endregion

    #region Audit Log

    private void AuditLogButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshAuditLogs();
        pnlAuditLog.Visibility = Visibility.Visible;
    }

    private void RefreshAuditLogs()
    {
        var stats = _secretServer.AuditService.GetStatistics();
        txtTotalRequests.Text = stats.TotalRequests.ToString("N0");
        txtSuccessRequests.Text = stats.SuccessfulRequests.ToString("N0");
        txtFailedRequests.Text = stats.FailedRequests.ToString("N0");
        txtUniqueClients.Text = stats.UniqueApiKeys.ToString("N0");

        var logs = _secretServer.AuditService.GetRecentLogs(200);
        lstAuditLogs.ItemsSource = logs;
    }

    private void RefreshAuditLogButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshAuditLogs();
        NotificationService.ShowSuccess("Actualizado", "Registro de auditoría actualizado.", 1);
    }

    private async void ExportAuditLogsButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var logs = _secretServer.AuditService.GetRecentLogs(2000);
            if (logs.Count == 0)
            {
                NotificationService.ShowWarning("Auditoría", "No hay registros de auditoría para exportar.");
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Exportar Registro de Auditoría",
                Filter = "Archivo CSV (*.csv)|*.csv",
                FileName = $"Arca_Auditoria_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
            };

            if (dialog.ShowDialog() == true)
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("Timestamp,ApiKeyName,ApiKeyId,ClientIdentity,Action,SecretKey,Success,ErrorMessage");
                foreach (var log in logs)
                {
                    var time = log.Timestamp.ToString("yyyy-MM-dd HH:mm:ss");
                    var name = SanitizeCsvCell(log.ApiKeyName);
                    var id = SanitizeCsvCell(log.ApiKeyId);
                    var client = SanitizeCsvCell(log.ClientIdentity);
                    var action = SanitizeCsvCell(log.Action);
                    var secret = SanitizeCsvCell(log.SecretKey);
                    var success = log.Success ? "OK" : "FAILED";
                    var error = SanitizeCsvCell(log.ErrorMessage);

                    sb.AppendLine($"{time},{name},{id},{client},{action},{secret},{success},{error}");
                }

                await System.IO.File.WriteAllTextAsync(dialog.FileName, sb.ToString(), System.Text.Encoding.UTF8);
                NotificationService.ShowSuccess("Exportación Exitosa", $"Se exportaron {logs.Count} registros a CSV.", 3);
            }
        }
        catch (Exception ex)
        {
            NotificationService.ShowError("Error al Exportar", ex.Message);
        }
    }

    private static string SanitizeCsvCell(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";

        var sanitized = value.Replace("\r", " ").Replace("\n", " ");
        // Mitigar inyección de fórmulas CSV en Excel/LibreOffice (=, +, -, @, tab)
        if (sanitized.Length > 0 && (sanitized[0] == '=' || sanitized[0] == '+' || sanitized[0] == '-' || sanitized[0] == '@' || sanitized[0] == '\t'))
        {
            sanitized = "'" + sanitized;
        }

        return $"\"{sanitized.Replace("\"", "\"\"")}\"";
    }

    private void CloseAuditLogButton_Click(object sender, RoutedEventArgs e)
    {
        pnlAuditLog.Visibility = Visibility.Collapsed;
    }

    #endregion

    #region Backup (Export/Import)

    private void BackupButton_Click(object sender, RoutedEventArgs e)
    {
        txtExportPassword.Password = "";
        txtExportPasswordConfirm.Password = "";
        txtImportPassword.Password = "";

        var count = _autoBackupService.GetSnapshotCount();
        var lastTime = _autoBackupService.LastBackupTime.HasValue 
            ? _autoBackupService.LastBackupTime.Value.ToString("HH:mm:ss")
            : "Al iniciar";

        txtAutoBackupStatus.Text = $"Instantáneas rotativas: {count} respaldos guardados (Último: {lastTime}).";
        pnlBackup.Visibility = Visibility.Visible;
    }

    private void CreateInstantAutoBackup_Click(object sender, RoutedEventArgs e)
    {
        var ok = _autoBackupService.CreateSnapshot();
        if (ok)
        {
            var count = _autoBackupService.GetSnapshotCount();
            txtAutoBackupStatus.Text = $"Instantáneas rotativas: {count} respaldos guardados (Último: {DateTime.Now:HH:mm:ss}).";
            NotificationService.ShowSuccess("Respaldo Creado", "Instantánea del baúl generada con éxito.", 2);
        }
        else
        {
            NotificationService.ShowWarning("Respaldo", "No se pudo crear la instantánea.");
        }
    }

    private void OpenBackupsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (System.IO.Directory.Exists(_autoBackupService.BackupDirectory))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = _autoBackupService.BackupDirectory,
                    UseShellExecute = true,
                    Verb = "open"
                });
            }
            else
            {
                NotificationService.ShowWarning("Carpeta no encontrada", "Aún no se han generado respaldos.");
            }
        }
        catch (Exception ex)
        {
            NotificationService.ShowError("Error al abrir carpeta", ex.Message);
        }
    }

    private void CloseBackupButton_Click(object sender, RoutedEventArgs e)
    {
        pnlBackup.Visibility = Visibility.Collapsed;
    }

    private async void ExportVaultButton_Click(object sender, RoutedEventArgs e)
    {
        var password = txtExportPassword.Password;
        var confirm = txtExportPasswordConfirm.Password;

        if (string.IsNullOrWhiteSpace(password))
        {
            NotificationService.ShowWarning("Validación", "Ingresa una contraseña para el respaldo.");
            return;
        }

        if (password != confirm)
        {
            NotificationService.ShowWarning("Validación", "Las contraseñas no coinciden.");
            return;
        }

        if (password.Length < 8)
        {
            NotificationService.ShowWarning("Validación", "La contraseña debe tener al menos 8 caracteres.");
            return;
        }

        var saveDialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Exportar Baúl",
            Filter = "Arca Vault Backup (*.arcavault)|*.arcavault",
            DefaultExt = ".arcavault",
            InitialDirectory = !string.IsNullOrEmpty(_settingsService.Current.DefaultExportDirectory) && Directory.Exists(_settingsService.Current.DefaultExportDirectory) 
                ? _settingsService.Current.DefaultExportDirectory 
                : null,
            FileName = $"arca-backup-{DateTime.Now:yyyy-MM-dd}"
        };

        if (saveDialog.ShowDialog() != true)
            return;

        try
        {
            await _exportService.ExportAsync(_secrets, _apiKeys, password, saveDialog.FileName);

            NotificationService.ShowSuccess("Exportación Completa",
                $"Baúl exportado con éxito.\n{_secrets.Count} secretos, {_apiKeys.Count} API Keys.", 5);

            pnlBackup.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            NotificationService.ShowError("Error de Exportación", $"Error al exportar baúl: {ex.Message}");
        }
    }

    private async void ImportVaultButton_Click(object sender, RoutedEventArgs e)
    {
        var password = txtImportPassword.Password;

        if (string.IsNullOrWhiteSpace(password))
        {
            NotificationService.ShowWarning("Validación", "Ingresa la contraseña del archivo de respaldo.");
            return;
        }

        var openDialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Importar Baúl",
            Filter = "Arca Vault Backup (*.arcavault)|*.arcavault",
            DefaultExt = ".arcavault"
        };

        if (openDialog.ShowDialog() != true)
            return;

        try
        {
            if (!await _exportService.IsValidExportFileAsync(openDialog.FileName))
            {
                NotificationService.ShowError("Archivo Inválido", "El archivo no es un respaldo válido de Arca.");
                return;
            }

            var exportData = await _exportService.LoadExportFileAsync(openDialog.FileName, password);
            if (exportData == null)
            {
                NotificationService.ShowError("Error de Importación", "No se pudo leer el archivo de respaldo.");
                return;
            }

            var overwrite = chkOverwriteExisting.IsChecked == true;
            var importApiKeys = chkImportApiKeys.IsChecked == true;

            int secretsImported = 0, secretsSkipped = 0;
            int apiKeysImported = 0, apiKeysSkipped = 0;

            foreach (var secret in exportData.Secrets)
            {
                if (!string.IsNullOrWhiteSpace(secret.Folder))
                {
                    _knownFolders.Add(secret.Folder.Trim());
                }

                var existing = _secrets.FirstOrDefault(s =>
                    s.Key.Equals(secret.Key, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.Folder, secret.Folder, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    if (overwrite)
                    {
                        var index = _secrets.IndexOf(existing);
                        _secrets[index] = existing with
                        {
                            Value = secret.Value,
                            Folder = secret.Folder,
                            Environment = secret.Environment,
                            Description = secret.Description,
                            ModifiedAt = DateTime.Now
                        };
                        secretsImported++;
                    }
                    else
                    {
                        secretsSkipped++;
                    }
                }
                else
                {
                    _secrets.Add(new SecretEntry(
                        Guid.NewGuid(),
                        secret.Key,
                        secret.Value,
                        secret.Folder,
                        secret.Description,
                        secret.Environment,
                        secret.Tags,
                        DateTime.Now,
                        null));
                    secretsImported++;
                }
            }

            SaveKnownFolders();

            if (importApiKeys && exportData.ApiKeys != null)
            {
                foreach (var key in exportData.ApiKeys)
                {
                    var existing = _apiKeys.FirstOrDefault(k => k.Name.Equals(key.Name, StringComparison.OrdinalIgnoreCase));

                    if (existing == null)
                    {
                        if (Enum.TryParse<AccessLevel>(key.AccessLevel, out var level))
                        {
                            var permissions = new ApiKeyPermissions(level, key.AllowedSecrets ?? [], key.AllowedPrefixes ?? [], key.CanList);
                            var importedKey = new ApiKeyEntry(
                                Guid.NewGuid(),
                                key.Name,
                                ApiKeyService.ComputeHash(Guid.NewGuid().ToString("N")),
                                key.Description,
                                key.CreatedAt,
                                null,
                                false,
                                permissions);

                            _apiKeys.Add(importedKey);
                            apiKeysImported++;
                        }
                    }
                    else
                    {
                        apiKeysSkipped++;
                    }
                }
            }

            await SaveSecretsAsync();
            if (importApiKeys)
            {
                await SaveApiKeysAsync();
            }

            UpdateSecretCount();
            RefreshFolders();
            RefreshList();

            var message = $"Importación finalizada:\n- Secretos: {secretsImported} importados, {secretsSkipped} omitidos.";
            if (importApiKeys)
            {
                message += $"\n- API Keys: {apiKeysImported} importadas (inactivas).";
            }

            NotificationService.ShowSuccess("Importación Completa", message, 6);
            pnlBackup.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            NotificationService.ShowError("Error de Importación", $"Error al importar baúl: {ex.Message}");
        }
    }

    #endregion

    #region Settings Management

    private void ApplyInitialSettings()
    {
        var s = _settingsService.Current;
        _autoBackupService.Configure(
            s.CustomBackupDirectory,
            s.AutoBackupIntervalHours,
            s.MaxAutoBackupSnapshots,
            s.AutoBackupEnabled);
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var s = _settingsService.Current;

        chkAutoBackupEnabled.IsChecked = s.AutoBackupEnabled;

        // Select interval item
        foreach (System.Windows.Controls.ComboBoxItem item in cmbAutoBackupInterval.Items)
        {
            if (int.TryParse(item.Tag?.ToString(), out var hours) && hours == s.AutoBackupIntervalHours)
            {
                cmbAutoBackupInterval.SelectedItem = item;
                break;
            }
        }

        // Select max snapshots item
        foreach (System.Windows.Controls.ComboBoxItem item in cmbMaxSnapshots.Items)
        {
            if (int.TryParse(item.Tag?.ToString(), out var count) && count == s.MaxAutoBackupSnapshots)
            {
                cmbMaxSnapshots.SelectedItem = item;
                break;
            }
        }

                // Select language item
        foreach (System.Windows.Controls.ComboBoxItem item in cmbLanguage.Items)
        {
            if (string.Equals(item.Tag?.ToString(), s.Language, StringComparison.OrdinalIgnoreCase))
            {
                cmbLanguage.SelectedItem = item;
                break;
            }
        }

        txtCustomBackupDir.Text = s.CustomBackupDirectory ?? "";
        txtDefaultExportDir.Text = s.DefaultExportDirectory ?? "";
        chkMinimizeToTray.IsChecked = s.MinimizeToTrayOnClose;
        chkAuditLogging.IsChecked = s.AuditLoggingEnabled;

        // Seguridad, IPC e IIS
        chkAllowIisUsersOnPipe.IsChecked = s.AllowIisUsersOnPipe;
        txtAdditionalPipeAccounts.Text = s.AdditionalAllowedPipeAccounts is { Count: > 0 }
            ? string.Join(", ", s.AdditionalAllowedPipeAccounts)
            : "";
        chkSingleServerInstance.IsChecked = s.SingleServerInstancePerMachine;

        foreach (System.Windows.Controls.ComboBoxItem item in cmbClipboardClearSeconds.Items)
        {
            if (int.TryParse(item.Tag?.ToString(), out var secs) && secs == s.ClipboardClearSeconds)
            {
                cmbClipboardClearSeconds.SelectedItem = item;
                break;
            }
        }

        foreach (System.Windows.Controls.ComboBoxItem item in cmbAuditRetentionDays.Items)
        {
            if (int.TryParse(item.Tag?.ToString(), out var days) && days == s.AuditRetentionDays)
            {
                cmbAuditRetentionDays.SelectedItem = item;
                break;
            }
        }

        // Servicio 24/7 y DPAPI Auto-Unseal
        var currentVaultDir = Path.GetDirectoryName(_vaultRepository.GetVaultPath()) ?? ArcaConstants.GetSharedServiceDataDirectory();
        txtServiceVaultDir.Text = string.IsNullOrWhiteSpace(s.ServiceVaultDirectory)
            ? currentVaultDir
            : s.ServiceVaultDirectory;
        chkPauseEmbeddedWhenServiceActive.IsChecked = s.PauseEmbeddedServerWhenServiceActive;

        foreach (System.Windows.Controls.ComboBoxItem item in cmbServiceStartupMode.Items)
        {
            if (string.Equals(item.Tag?.ToString(), s.ServiceStartupMode, StringComparison.OrdinalIgnoreCase))
            {
                cmbServiceStartupMode.SelectedItem = item;
                break;
            }
        }

        RefreshServiceStatusUi();

        pnlSettings.Visibility = Visibility.Visible;
    }

    private void BrowseBackupDir_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Selecciona la carpeta para almacenar los respaldos automáticos",
            UseDescriptionForTitle = true
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            txtCustomBackupDir.Text = dialog.SelectedPath;
        }
    }

    private void BrowseExportDir_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Selecciona la carpeta predeterminada para exportaciones de baúl",
            UseDescriptionForTitle = true
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            txtDefaultExportDir.Text = dialog.SelectedPath;
        }
    }

    private void CloseSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        pnlSettings.Visibility = Visibility.Collapsed;
    }

    private void SaveSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        int intervalHours = 6;
        if (cmbAutoBackupInterval.SelectedItem is System.Windows.Controls.ComboBoxItem intervalItem &&
            int.TryParse(intervalItem.Tag?.ToString(), out var parsedHours))
        {
            intervalHours = parsedHours;
        }

        int maxSnapshots = 15;
        if (cmbMaxSnapshots.SelectedItem is System.Windows.Controls.ComboBoxItem snapshotItem &&
            int.TryParse(snapshotItem.Tag?.ToString(), out var parsedCount))
        {
            maxSnapshots = parsedCount;
        }

                var selectedLang = "es";
        if (cmbLanguage.SelectedItem is System.Windows.Controls.ComboBoxItem langItem &&
            langItem.Tag is string tag && !string.IsNullOrEmpty(tag))
        {
            selectedLang = tag;
        }

        var customBackup = txtCustomBackupDir.Text.Trim();
        var defaultExport = txtDefaultExportDir.Text.Trim();

        int clipboardClearSeconds = 30;
        if (cmbClipboardClearSeconds.SelectedItem is System.Windows.Controls.ComboBoxItem clipItem &&
            int.TryParse(clipItem.Tag?.ToString(), out var parsedClipSecs))
        {
            clipboardClearSeconds = parsedClipSecs;
        }

        int auditRetentionDays = 90;
        if (cmbAuditRetentionDays.SelectedItem is System.Windows.Controls.ComboBoxItem retItem &&
            int.TryParse(retItem.Tag?.ToString(), out var parsedRetDays))
        {
            auditRetentionDays = parsedRetDays;
        }

        var current = _settingsService.Current;
        var additionalAccounts = ParseAccountList(txtAdditionalPipeAccounts.Text);
        var allowIis = chkAllowIisUsersOnPipe.IsChecked == true;
        var singleInstance = chkSingleServerInstance.IsChecked == true;

        var ipcAclChanged =
            current.AllowIisUsersOnPipe != allowIis ||
            current.AuditRetentionDays != auditRetentionDays ||
            !(current.AdditionalAllowedPipeAccounts ?? []).SequenceEqual(additionalAccounts, StringComparer.OrdinalIgnoreCase);

        var singleInstanceChanged = current.SingleServerInstancePerMachine != singleInstance;

        var serviceStartupMode = "auto";
        if (cmbServiceStartupMode.SelectedItem is System.Windows.Controls.ComboBoxItem startupItem &&
            startupItem.Tag is string startupTag && !string.IsNullOrEmpty(startupTag))
        {
            serviceStartupMode = startupTag;
        }

        var pauseEmbedded = chkPauseEmbeddedWhenServiceActive.IsChecked == true;
        var startupModeChanged = !string.Equals(current.ServiceStartupMode, serviceStartupMode, StringComparison.OrdinalIgnoreCase);

        var serviceVaultDir = txtServiceVaultDir.Text.Trim();
        var updated = new AppSettings
        {
            AutoBackupEnabled = chkAutoBackupEnabled.IsChecked == true,
            AutoBackupIntervalHours = intervalHours,
            MaxAutoBackupSnapshots = maxSnapshots,
            CustomBackupDirectory = string.IsNullOrWhiteSpace(customBackup) ? null : customBackup,
            DefaultExportDirectory = string.IsNullOrWhiteSpace(defaultExport) ? null : defaultExport,
            MinimizeToTrayOnClose = chkMinimizeToTray.IsChecked == true,
            Language = selectedLang,
            AuditLoggingEnabled = chkAuditLogging.IsChecked == true,
            AllowIisUsersOnPipe = allowIis,
            AdditionalAllowedPipeAccounts = additionalAccounts,
            SingleServerInstancePerMachine = singleInstance,
            AuditRetentionDays = auditRetentionDays,
            ClipboardClearSeconds = clipboardClearSeconds,
            AutoUnsealEnabled = DpapiAutoUnsealService.HasUnsealFile(_vaultRepository.GetVaultPath()),
            ServiceVaultDirectory = string.IsNullOrWhiteSpace(serviceVaultDir) ? null : serviceVaultDir,
            ServiceStartupMode = serviceStartupMode,
            PauseEmbeddedServerWhenServiceActive = pauseEmbedded
        };

        _settingsService.Save(updated);
        LocalizationService.SetLanguage(updated.Language);

        if (ipcAclChanged)
        {
            ReloadSecretServer(updated);
        }
        else
        {
            _secretServer.AuditService.IsEnabled = updated.AuditLoggingEnabled;
        }

        ApplyEmbeddedServerPolicy(updated);
        UpdateStatusBar();

        if (startupModeChanged && QueryWindowsServiceState(ArcaConstants.WindowsServiceName) != "NOT_INSTALLED")
        {
            _ = RunElevatedAsync("sc.exe", $"config \"{ArcaConstants.WindowsServiceName}\" start= {serviceStartupMode}");
        }

        _autoBackupService.Configure(
            updated.CustomBackupDirectory,
            updated.AutoBackupIntervalHours,
            updated.MaxAutoBackupSnapshots,
            updated.AutoBackupEnabled);

        pnlSettings.Visibility = Visibility.Collapsed;

        var savedMsg = ipcAclChanged
            ? "Preferencias guardadas y servidor IPC recargado con las nuevas ACLs."
            : "Preferencias actualizadas correctamente.";
        if (singleInstanceChanged)
        {
            savedMsg += "\nEl modo de instancia única aplicará al reiniciar Arca.NET.";
        }

        NotificationService.ShowSuccess("Ajustes Guardados", savedMsg, 4);
    }

    private static List<string> ParseAccountList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        return raw
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(a => a.Trim())
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void RefreshServiceStatus_Click(object sender, RoutedEventArgs e)
    {
        RefreshServiceStatusUi();
        NotificationService.ShowInfo("Servicio 24/7", txtServiceStatusBadge.Text, 3);
    }

    private void RefreshServiceStatusUi()
    {
        var state = QueryWindowsServiceState(ArcaConstants.WindowsServiceName);
        var isInstalled = state != "NOT_INSTALLED";
        var isRunning = state == "RUNNING";

        txtServiceStatusBadge.Text = state switch
        {
            "RUNNING" => LocalizationService.GetString("Service_Status_Running", "🟢 Activo (Sirviendo en arca-vault-service)"),
            "STOPPED" => LocalizationService.GetString("Service_Status_Stopped", "🟡 Instalado pero detenido"),
            _ => LocalizationService.GetString("Service_Status_NotInstalled", "⚪ No instalado (Usando servidor embebido WPF)")
        };

        btnInstallService.IsEnabled = !isInstalled;
        btnStartService.IsEnabled = isInstalled && !isRunning;
        btnStopService.IsEnabled = isRunning;
        btnRestartService.IsEnabled = isInstalled;
        btnUninstallService.IsEnabled = isInstalled;

        var hasUnseal = DpapiAutoUnsealService.HasUnsealFile(_vaultRepository.GetVaultPath());
        txtAutoUnsealStatus.Text = hasUnseal
            ? LocalizationService.GetString("Service_AutoUnseal_Enabled", "🟢 Activo — Archivo vault.unseal protegido con DPAPI en esta máquina.")
            : LocalizationService.GetString("Service_AutoUnseal_Disabled", "⚪ Desactivado — El servicio permanecerá bloqueado hasta activar Auto-Unseal.");

        btnEnableAutoUnseal.IsEnabled = !hasUnseal;
        btnRevokeAutoUnseal.IsEnabled = hasUnseal;
    }

    private string? ResolveServiceExecutablePath()
    {
        var baseDir = AppDomain.CurrentDomain.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "Service", "Arca.Service.exe"),
            Path.Combine(baseDir, "Arca.Service.exe"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Arca.Service", "bin", "Release", "net10.0", "Arca.Service.exe")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Arca.Service", "bin", "Debug", "net10.0", "Arca.Service.exe"))
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return path;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Seleccionar Arca.Service.exe",
            Filter = "Arca.Service.exe|Arca.Service.exe|Ejecutables (*.exe)|*.exe"
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    private static string GetServiceManagerLogPath()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Arca", "Logs");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "service-manager.log");
    }

    private static async Task<(bool Success, string? Error)> RunElevatedPowerShellAsync(string operationName, string scriptBody)
    {
        var logPath = GetServiceManagerLogPath();
        var errorFile = Path.Combine(Path.GetTempPath(), $"arca-svc-{Guid.NewGuid():N}.err");
        var escapedErr = errorFile.Replace("'", "''");
        var escapedLog = logPath.Replace("'", "''");

        // Envolver el script para registrar salida/errores en service-manager.log y devolver el mensaje exacto a la UI
        var wrapped =
            "$ErrorActionPreference = 'Stop';\n" +
            $"Add-Content -Path '{escapedLog}' -Value (\"`n[\" + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + \"] === {operationName} ===\") -Encoding UTF8;\n" +
            "try {\n" +
            scriptBody + "\n" +
            $"  Add-Content -Path '{escapedLog}' -Value 'RESULT: OK' -Encoding UTF8;\n" +
            "  exit 0\n" +
            "} catch {\n" +
            "  $msg = $_.Exception.Message;\n" +
            $"  Set-Content -Path '{escapedErr}' -Value $msg -Encoding UTF8;\n" +
            $"  Add-Content -Path '{escapedLog}' -Value ('ERROR: ' + $msg) -Encoding UTF8;\n" +
            "  exit 1\n" +
            "}";

        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapped));
        var (ok, err) = await RunElevatedAsync("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}");

        string? detailedError = err;
        try
        {
            if (File.Exists(errorFile))
            {
                var content = (await File.ReadAllTextAsync(errorFile)).Trim();
                if (!string.IsNullOrWhiteSpace(content))
                    detailedError = content;
                File.Delete(errorFile);
            }
        }
        catch { }

        return (ok, detailedError);
    }

    private static async Task<(bool Success, string? Error)> RunElevatedAsync(string fileName, string arguments)
    {
        try
        {
            var isAdmin = new System.Security.Principal.WindowsPrincipal(
                System.Security.Principal.WindowsIdentity.GetCurrent())
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = true,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                Verb = isAdmin ? "" : "runas"
            };

            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null)
                return (false, "No se pudo iniciar el proceso de administración del servicio.");

            await proc.WaitForExitAsync();
            return proc.ExitCode == 0
                ? (true, null)
                : (false, $"El comando finalizó con código {proc.ExitCode}. Revisa %LOCALAPPDATA%\\Arca\\Logs\\service-manager.log");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "Operación cancelada por el usuario (UAC).");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private async void InstallService_Click(object sender, RoutedEventArgs e)
    {
        var serviceExe = ResolveServiceExecutablePath();
        if (string.IsNullOrWhiteSpace(serviceExe))
            return;

        var vaultDir = string.IsNullOrWhiteSpace(txtServiceVaultDir.Text)
            ? (Path.GetDirectoryName(_vaultRepository.GetVaultPath()) ?? ArcaConstants.GetSharedServiceDataDirectory())
            : txtServiceVaultDir.Text.Trim();

        var startupMode = (cmbServiceStartupMode.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString() ?? "auto";
        var psStartup = startupMode == "demand" ? "Manual" : "Automatic";

        var escapedExe = serviceExe.Replace("'", "''");
        var escapedDir = vaultDir.Replace("'", "''");
        var svcName = ArcaConstants.WindowsServiceName;

        var delayedCmd = startupMode == "delayed-auto"
            ? $"  & sc.exe config '{svcName}' start= delayed-auto | Out-Null;\n"
            : "";

        var script =
            $"  New-Item -ItemType Directory -Path '{escapedDir}' -Force | Out-Null;\n" +
            $"  $existing = Get-Service -Name '{svcName}' -ErrorAction SilentlyContinue;\n" +
            $"  if ($existing) {{\n" +
            $"    if ($existing.Status -ne 'Stopped') {{ Stop-Service -Name '{svcName}' -Force -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 700 }}\n" +
            $"    & sc.exe delete '{svcName}' | Out-Null;\n" +
            $"    Start-Sleep -Seconds 2;\n" +
            $"  }}\n" +
            $"  $binPath = '\"{escapedExe}\" --Arca:VaultDirectory=\"{escapedDir}\"';\n" +
            $"  New-Service -Name '{svcName}' -BinaryPathName $binPath -DisplayName 'Arca.NET Vault Service' -Description 'Servicio 24/7 de Arca.NET para secretos locales via Named Pipes.' -StartupType {psStartup} | Out-Null;\n" +
            delayedCmd +
            $"  & sc.exe failure '{svcName}' reset= 86400 actions= restart/5000/restart/15000/restart/30000 | Out-Null;\n" +
            $"  Start-Service -Name '{svcName}';";

        var (ok, err) = await RunElevatedPowerShellAsync("INSTALL", script);

        await Task.Delay(700);
        RefreshServiceStatusUi();
        ApplyEmbeddedServerPolicy(_settingsService.Current);
        UpdateStatusBar();

        if (ok)
        {
            var unsealHint = DpapiAutoUnsealService.HasUnsealFile(_vaultRepository.GetVaultPath())
                ? "ArcaVaultService instalado e iniciado correctamente."
                : "ArcaVaultService instalado e iniciado. Activa 'Auto-Unseal' abajo para que sirva secretos automáticamente 24/7.";
            NotificationService.ShowSuccess("Servicio Instalado", unsealHint, 6);
        }
        else
        {
            NotificationService.ShowError("Error al Instalar Servicio", err ?? "No se pudo completar la instalación.");
        }
    }

    private async void StartService_Click(object sender, RoutedEventArgs e)
    {
        var (ok, err) = await RunElevatedPowerShellAsync("START", $"  Start-Service -Name '{ArcaConstants.WindowsServiceName}';");
        await Task.Delay(700);
        RefreshServiceStatusUi();
        ApplyEmbeddedServerPolicy(_settingsService.Current);
        UpdateStatusBar();

        if (ok) NotificationService.ShowSuccess("Servicio Iniciado", "ArcaVaultService está activo en arca-vault-service.", 3);
        else NotificationService.ShowError("Error al Iniciar Servicio", err ?? "No se pudo iniciar el servicio.");
    }

    private async void StopService_Click(object sender, RoutedEventArgs e)
    {
        var (ok, err) = await RunElevatedPowerShellAsync("STOP", $"  Stop-Service -Name '{ArcaConstants.WindowsServiceName}' -Force;");
        await Task.Delay(700);
        RefreshServiceStatusUi();
        ApplyEmbeddedServerPolicy(_settingsService.Current);
        UpdateStatusBar();

        if (ok) NotificationService.ShowSuccess("Servicio Detenido", "ArcaVaultService detenido. Ahora puedes actualizar binarios con seguridad.", 4);
        else NotificationService.ShowError("Error al Detener Servicio", err ?? "No se pudo detener el servicio.");
    }

    private async void RestartService_Click(object sender, RoutedEventArgs e)
    {
        var (ok, err) = await RunElevatedPowerShellAsync("RESTART", $"  Restart-Service -Name '{ArcaConstants.WindowsServiceName}' -Force;");

        await Task.Delay(800);
        RefreshServiceStatusUi();
        ApplyEmbeddedServerPolicy(_settingsService.Current);
        UpdateStatusBar();

        if (ok) NotificationService.ShowSuccess("Servicio Reiniciado", "ArcaVaultService reiniciado correctamente.", 3);
        else NotificationService.ShowError("Error al Reiniciar Servicio", err ?? "No se pudo reiniciar el servicio.");
    }

    private async void UninstallService_Click(object sender, RoutedEventArgs e)
    {
        var confirmed = await DialogService.ConfirmDangerousAsync(
            "Quitar Servicio de Windows",
            "¿Deseas detener y desinstalar ArcaVaultService?\n\nTus archivos del baúl (vault.vlt y vault.keys) NO serán eliminados.",
            "Quitar Servicio",
            "Cancelar");

        if (!confirmed) return;

        var svcName = ArcaConstants.WindowsServiceName;
        var script =
            $"  Stop-Service -Name '{svcName}' -Force -ErrorAction SilentlyContinue;\n" +
            $"  Start-Sleep -Milliseconds 700;\n" +
            $"  & sc.exe delete '{svcName}' | Out-Null;";
        var (ok, err) = await RunElevatedPowerShellAsync("UNINSTALL", script);

        await Task.Delay(800);
        RefreshServiceStatusUi();
        ApplyEmbeddedServerPolicy(_settingsService.Current);
        UpdateStatusBar();

        if (ok)
        {
            NotificationService.ShowSuccess("Servicio Eliminado", "ArcaVaultService fue desinstalado. El baúl permanece intacto y disponible en la app.", 5);
        }
        else
        {
            NotificationService.ShowError("Error al Quitar Servicio", err ?? "No se pudo desinstalar el servicio.");
        }
    }

    private static string QueryWindowsServiceState(string serviceName)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = $"query \"{serviceName}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null) return "NOT_INSTALLED";
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(2000);

            if (output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
                return "RUNNING";
            if (output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase) ||
                output.Contains("PAUSED", StringComparison.OrdinalIgnoreCase))
                return "STOPPED";
        }
        catch { }

        return "NOT_INSTALLED";
    }

    private async void EnableAutoUnseal_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var vaultPath = _vaultRepository.GetVaultPath();
            var metadata = await _vaultRepository.LoadMetadataAsync();
            if (metadata == null)
            {
                NotificationService.ShowError("Auto-Unseal", "No se encontró el archivo del baúl.");
                return;
            }

            DpapiAutoUnsealService.SealKey(vaultPath, _derivedKey, metadata.Salt, UnsealScope.LocalMachine);

            var current = _settingsService.Current;
            current.AutoUnsealEnabled = true;
            _settingsService.Save(current);

            RefreshServiceStatusUi();
            NotificationService.ShowSuccess(
                "Auto-Unseal Activado",
                "Clave sellada con Windows DPAPI en esta máquina. Arca.Service podrá desbloquear el baúl automáticamente 24/7.",
                5);
        }
        catch (Exception ex)
        {
            NotificationService.ShowError("Error Auto-Unseal", ex.Message);
        }
    }

    private async void RevokeAutoUnseal_Click(object sender, RoutedEventArgs e)
    {
        var confirmed = await DialogService.ConfirmDangerousAsync(
            "Revocar Auto-Unseal DPAPI",
            "Se sobrescribirá y eliminará vault.unseal.\n\nSi Arca.Service está ejecutándose, bloqueará el baúl automáticamente hasta volver a activar Auto-Unseal.",
            "Revocar",
            "Cancelar");

        if (!confirmed) return;

        try
        {
            DpapiAutoUnsealService.RevokeUnsealFile(_vaultRepository.GetVaultPath());

            var current = _settingsService.Current;
            current.AutoUnsealEnabled = false;
            _settingsService.Save(current);

            RefreshServiceStatusUi();
            NotificationService.ShowSuccess("Auto-Unseal Revocado", "Archivo vault.unseal eliminado de forma segura.", 4);
        }
        catch (Exception ex)
        {
            NotificationService.ShowError("Error", ex.Message);
        }
    }

    private void BrowseServiceVaultDir_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Selecciona la carpeta del baúl que usará ArcaVaultService (ej. C:\\ProgramData\\Arca)",
            UseDescriptionForTitle = true
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            txtServiceVaultDir.Text = dialog.SelectedPath;
        }
    }

    private void CopyServiceInstallCmd_Click(object sender, RoutedEventArgs e)
    {
        var targetDir = string.IsNullOrWhiteSpace(txtServiceVaultDir.Text)
            ? (Path.GetDirectoryName(_vaultRepository.GetVaultPath()) ?? ArcaConstants.GetSharedServiceDataDirectory())
            : txtServiceVaultDir.Text.Trim();

        var cmd = $".\\Install-ArcaService.ps1 -VaultDirectory \"{targetDir}\"";
        Clipboard.SetText(cmd);
        NotificationService.ShowSuccess("Comando Copiado", "Ejecútalo en PowerShell como Administrador dentro de la carpeta Arca.Service\\Scripts.", 5);
    }

    #endregion

    #region About

    private void AboutButton_Click(object sender, RoutedEventArgs e)
    {
        CloseAllOpenModals();
        pnlAbout.Visibility = Visibility.Visible;
    }

    private void CloseAboutButton_Click(object sender, RoutedEventArgs e)
    {
        pnlAbout.Visibility = Visibility.Collapsed;
    }

    private void OpenGitHub_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://github.com/martir5913/Arca.NET",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            NotificationService.ShowError("Error", $"No se pudo abrir el navegador: {ex.Message}");
        }
    }

    private void CopyGitHub_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText("https://github.com/martir5913/Arca.NET");
            NotificationService.ShowSuccess("Copiado", "Enlace de GitHub copiado al portapapeles.", 3);
        }
        catch (Exception ex)
        {
            NotificationService.ShowError("Error", $"Error al copiar: {ex.Message}");
        }
    }

    private void SendEmail_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "mailto:martir.dev@gmail.com?subject=Consulta%20Arca.NET",
                UseShellExecute = true
            });
        }
        catch
        {
            System.Windows.Clipboard.SetText("martir.dev@gmail.com");
            NotificationService.ShowSuccess("Copiado", "Correo martir.dev@gmail.com copiado al portapapeles.", 3);
        }
    }

    #endregion

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            CloseAllOpenModals();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    private void CloseAllOpenModals()
    {
        if (pnlAbout.Visibility == Visibility.Visible) pnlAbout.Visibility = Visibility.Collapsed;
        if (pnlSettings.Visibility == Visibility.Visible) pnlSettings.Visibility = Visibility.Collapsed;
        if (pnlApiKeys.Visibility == Visibility.Visible) pnlApiKeys.Visibility = Visibility.Collapsed;
        if (pnlAuditLog.Visibility == Visibility.Visible) pnlAuditLog.Visibility = Visibility.Collapsed;
        if (pnlBackup.Visibility == Visibility.Visible) pnlBackup.Visibility = Visibility.Collapsed;
        if (pnlDialog.Visibility == Visibility.Visible) pnlDialog.Visibility = Visibility.Collapsed;
        if (pnlMoveDialog.Visibility == Visibility.Visible) pnlMoveDialog.Visibility = Visibility.Collapsed;
        if (pnlFolderDialog.Visibility == Visibility.Visible) pnlFolderDialog.Visibility = Visibility.Collapsed;
    }

    private void LockButton_Click(object sender, RoutedEventArgs e)
    {
        // ShowLoginWindow desuscribe OnMainWindowClosing y cierra MainWindow,
        // ejecutando OnClosed (detiene servidor, limpia colecciones y borra _derivedKey de RAM).
        if (Application.Current is App app)
        {
            app.ShowLoginWindow();
        }
    }
}