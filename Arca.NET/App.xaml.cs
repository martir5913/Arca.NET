using Arca.NET.Services;
using Arca.NET.Views;
using System.Windows;
using Application = System.Windows.Application;

namespace Arca.NET;

public partial class App : Application
{
    private static Mutex? _instanceMutex;
    private TrayIconService? _trayIcon;
    private LoginWindow? _loginWindow;
    private MainWindow? _mainWindow;

    // Estado global
    public static bool IsVaultUnlocked { get; set; }
    public static int SecretCount { get; set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        var settingsService = new Arca.Core.Services.SettingsService();

        var mutexName = settingsService.Current.SingleServerInstancePerMachine
            ? @"Global\ArcaNET_Server"
            : $@"Local\ArcaNET_{Environment.UserName.ToLowerInvariant()}";
        _instanceMutex = new Mutex(true, mutexName, out bool isNewInstance);

        if (!isNewInstance)
        {
            var scopeMessage = settingsService.Current.SingleServerInstancePerMachine
                ? "Arca.NET ya se encuentra en ejecución en este servidor (modo instancia única por máquina)."
                : $"Arca.NET ya se encuentra en ejecución para el usuario '{Environment.UserName}'.\n\nRevisa el icono en la bandeja del sistema (junto al reloj).";

            System.Windows.MessageBox.Show(
                scopeMessage,
                "Arca.NET",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            Shutdown();
            return;
        }

        base.OnStartup(e);

        // Inicializar idioma según configuración
        try
        {
            LocalizationService.SetLanguage(settingsService.Current.Language);
        }
        catch { }

        // Inicializar el icono de la bandeja del sistema
        _trayIcon = new TrayIconService();
        _trayIcon.ShowWindowRequested += OnShowWindowRequested;
        _trayIcon.LockVaultRequested += OnLockVaultRequested;
        _trayIcon.ExitRequested += OnExitRequested;
        _trayIcon.Show();

        // Validar si se abrió un archivo .vlt por línea de comandos
        string? initialVaultPath = null;
        if (e.Args.Length > 0 && !string.IsNullOrWhiteSpace(e.Args[0]))
        {
            var candidate = e.Args[0].Trim();
            if (System.IO.Path.GetExtension(candidate).Equals(".vlt", StringComparison.OrdinalIgnoreCase) &&
                System.IO.File.Exists(candidate))
            {
                initialVaultPath = System.IO.Path.GetFullPath(candidate);
            }
        }

        // Mostrar ventana de login
        if (initialVaultPath != null)
        {
            OpenVaultFromPath(initialVaultPath);
        }
        else
        {
            ShowLoginWindow();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayIcon?.Dispose();

        if (_instanceMutex != null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch { }
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }

        base.OnExit(e);
    }

    public void ShowLoginWindow()
    {
        // Cerrar MainWindow realmente (desuscribiendo OnMainWindowClosing para que OnClosed detenga el servidor y limpie memoria)
        if (_mainWindow != null)
        {
            _mainWindow.Closing -= OnMainWindowClosing;
            _mainWindow.Close();
            _mainWindow = null;
        }

        _loginWindow = new LoginWindow();
        _loginWindow.Closing += OnLoginWindowClosing;
        _loginWindow.Show();
        _loginWindow.Activate();

        IsVaultUnlocked = false;
        _trayIcon?.UpdateStatus(false, 0);
    }

    public void ShowMainWindow(
        byte[] derivedKey,
        Arca.Core.Interfaces.IVaultRepository vaultRepository,
        Arca.Core.Interfaces.IAesGcmService aesGcmService,
        Arca.Core.Interfaces.IKeyDerivationService keyDerivationService,
        bool minimizeToTray = true)
    {
        // Cerrar LoginWindow
        if (_loginWindow != null)
        {
            _loginWindow.Closing -= OnLoginWindowClosing;
            _loginWindow.Close();
            _loginWindow = null;
        }

        _mainWindow = new MainWindow(derivedKey, vaultRepository, aesGcmService, keyDerivationService);
        _mainWindow.Closing += OnMainWindowClosing;

        IsVaultUnlocked = true;
        _trayIcon?.UpdateStatus(true, SecretCount);

        if (minimizeToTray)
        {
            // No mostrar la ventana, solo inicializarla y minimizar a bandeja
            _mainWindow.Show();
            _mainWindow.Hide();
            _trayIcon?.ShowNotification("Arca", "Vault desbloqueado. Ejecutándose en segundo plano.\nHaz doble clic en el icono para abrir.");
        }
        else
        {
            _mainWindow.Show();
            _mainWindow.Activate();
            _trayIcon?.ShowNotification("Arca", "Vault desbloqueado.");
        }
    }

    public void UpdateSecretCount(int count)
    {
        SecretCount = count;
        _trayIcon?.UpdateStatus(IsVaultUnlocked, count);
    }

    public void MinimizeToTray(bool showNotification = true)
    {
        _mainWindow?.Hide();
        _loginWindow?.Hide();

        if (showNotification)
        {
            if (IsVaultUnlocked)
            {
                _trayIcon?.ShowNotification("Arca", "Ejecutándose en segundo plano.\nHaz doble clic en el icono para abrir.");
            }
            else
            {
                _trayIcon?.ShowNotification("Arca", "Vault bloqueado. Ejecutándose en segundo plano.\nHaz doble clic en el icono para desbloquear.");
            }
        }
    }

    private void OnShowWindowRequested(object? sender, EventArgs e)
    {
        if (IsVaultUnlocked && _mainWindow != null)
        {
            _mainWindow.Show();
            _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Activate();
        }
        else
        {
            if (_loginWindow == null)
            {
                ShowLoginWindow();
            }
            else
            {
                _loginWindow.Show();
                _loginWindow.WindowState = WindowState.Normal;
                _loginWindow.Activate();
            }
        }
    }

    private void OnLockVaultRequested(object? sender, EventArgs e)
    {
        // Cerrar MainWindow y volver a Login
        ShowLoginWindow();
        _trayIcon?.ShowNotification("Arca", "Vault bloqueado.");
    }

    private void OnExitRequested(object? sender, EventArgs e)
    {
        if (_mainWindow != null)
        {
            _mainWindow.Closing -= OnMainWindowClosing;
            _mainWindow.Close();
            _mainWindow = null;
        }

        if (_loginWindow != null)
        {
            _loginWindow.Closing -= OnLoginWindowClosing;
            _loginWindow.Close();
            _loginWindow = null;
        }

        _trayIcon?.Hide();
        Shutdown();
    }

    private void OnLoginWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // Si no está desbloqueado, minimizar a bandeja en lugar de cerrar
        if (!IsVaultUnlocked)
        {
            e.Cancel = true;
            MinimizeToTray();
        }
    }

    private void OnMainWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // Minimizar a bandeja en lugar de cerrar
        e.Cancel = true;
        MinimizeToTray();
    }

    /// <summary>
    /// Abre un vault desde una ruta específica.
    /// </summary>
    public void OpenVaultFromPath(string vaultPath)
    {
        // Cerrar ventanas actuales
        if (_mainWindow != null)
        {
            _mainWindow.Closing -= OnMainWindowClosing;
            _mainWindow.Close();
            _mainWindow = null;
        }

        if (_loginWindow != null)
        {
            _loginWindow.Closing -= OnLoginWindowClosing;
            _loginWindow.Close();
            _loginWindow = null;
        }

        // Crear nueva ventana de login con el vault especificado
        _loginWindow = new LoginWindow(vaultPath);
        _loginWindow.Closing += OnLoginWindowClosing;
        _loginWindow.Show();
        _loginWindow.Activate();

        IsVaultUnlocked = false;
        _trayIcon?.UpdateStatus(false, 0);
    }
}
