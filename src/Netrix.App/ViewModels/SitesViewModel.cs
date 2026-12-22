using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Netrix.App.Services;
using Netrix.Core.Models;
using Netrix.Core.Networking;
using Netrix.Data;
using Netrix.Data.Vault;

namespace Netrix.App.ViewModels;

public sealed partial class CredentialRow(Credential credential) : ObservableObject
{
    public const string Mask = "••••••••";

    public Credential Credential { get; } = credential;
    public string Title => Credential.Title;
    public string KindText => SitesViewModel.KindLabel(Credential.Kind);
    public string Username => string.IsNullOrEmpty(Credential.Username) ? "—" : Credential.Username;
    public string? Url => Credential.Url;
    public string? Notes => Credential.Notes;
    public bool HasSecret => Credential.EncryptedSecret is { Length: > 0 };

    [ObservableProperty]
    private string _displayPassword = credential.EncryptedSecret is { Length: > 0 } ? Mask : "—";

    [ObservableProperty]
    private bool _isRevealed;
}

public sealed record KindOption(CredentialKind Kind, string Label);

public partial class SitesViewModel : ObservableObject
{
    private readonly AppState _app;
    private readonly SiteRepository _repo;
    private readonly VaultService _vault;

    private readonly VaultBackup _backup;

    public SitesViewModel(AppState app, SiteRepository repo, VaultService vault, VaultBackup backup)
    {
        _app = app;
        _repo = repo;
        _vault = vault;
        _backup = backup;
        _vault.StateChanged += state => Application.Current.Dispatcher.BeginInvoke(() =>
        {
            VaultState = state;
            if (state != Data.Vault.VaultState.Unlocked)
            {
                foreach (var row in Credentials) Hide(row);
                CancelCredential();
            }
        });
    }

    public AppState App => _app;

    public static IReadOnlyList<KindOption> KindOptions { get; } =
    [
        new(CredentialKind.Device, "Device"),
        new(CredentialKind.DeviceGroup, "Device group"),
        new(CredentialKind.App, "App"),
        new(CredentialKind.Cloud, "Cloud account"),
        new(CredentialKind.Other, "Other"),
    ];

    public IReadOnlyList<KindOption> KindChoices => KindOptions;

    public static string KindLabel(CredentialKind kind) => KindOptions.First(k => k.Kind == kind).Label;

    // ---- Site list / detail --------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSite))]
    [NotifyCanExecuteChangedFor(nameof(SaveSiteCommand), nameof(DeleteSiteCommand), nameof(MakeActiveCommand), nameof(AddCredentialCommand))]
    private Site? _selectedSite;

    public bool HasSite => SelectedSite is not null;

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string? _clientName;
    [ObservableProperty] private string? _address;
    [ObservableProperty] private string? _contact;
    [ObservableProperty] private string? _notes;
    [ObservableProperty] private string _subnetsText = "";
    [ObservableProperty] private string? _message;

    public ObservableCollection<Device> Devices { get; } = [];
    public ObservableCollection<CredentialRow> Credentials { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVaultNotSetUp), nameof(IsVaultLocked), nameof(IsVaultUnlocked))]
    [NotifyCanExecuteChangedFor(nameof(AddCredentialCommand))]
    private VaultState _vaultState = Data.Vault.VaultState.Locked;

    public bool IsVaultNotSetUp => VaultState == Data.Vault.VaultState.NotSetUp;
    public bool IsVaultLocked => VaultState == Data.Vault.VaultState.Locked;
    public bool IsVaultUnlocked => VaultState == Data.Vault.VaultState.Unlocked;

    [ObservableProperty] private bool _isBusy;

    public async Task LoadAsync()
    {
        VaultState = await _vault.GetStateAsync();
        await _app.ReloadSitesAsync();
        SelectedSite ??= _app.ActiveSite;
    }

    partial void OnSelectedSiteChanged(Site? value) => _ = LoadDetailAsync(value);

    private int _detailLoad;

    private async Task LoadDetailAsync(Site? summary)
    {
        CancelCredential();
        Devices.Clear();
        Credentials.Clear();
        Message = null;
        if (summary is null) { _detailLoad++; return; }

        var load = ++_detailLoad;
        var site = await _repo.GetSiteAsync(summary.Id);
        if (site is null || load != _detailLoad) return; // another site was picked meanwhile

        Name = site.Name;
        ClientName = site.ClientName;
        Address = site.Address;
        Contact = site.Contact;
        Notes = site.Notes;
        SubnetsText = string.Join(", ", site.Subnets);
        foreach (var d in site.Devices.OrderBy(d => Ipv4Subnet.SortKey(d.IpAddress)))
            Devices.Add(d);
        foreach (var c in site.Credentials.OrderBy(c => c.Kind).ThenBy(c => c.Title))
            Credentials.Add(new CredentialRow(c));
    }

    [RelayCommand]
    private async Task NewSiteAsync()
    {
        var site = new Site { Name = "New site" };
        await _repo.SaveSiteAsync(site);
        await _app.ReloadSitesAsync(_app.ActiveSite?.Id ?? site.Id);
        SelectedSite = _app.Sites.FirstOrDefault(s => s.Id == site.Id);
        Message = "New site created. Fill in the details and press Save.";
    }

    [RelayCommand(CanExecute = nameof(HasSite))]
    private async Task SaveSiteAsync()
    {
        if (SelectedSite is null) return;
        if (string.IsNullOrWhiteSpace(Name)) { Message = "A site needs a name."; return; }

        var subnets = new List<string>();
        foreach (var part in SubnetsText.Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Ipv4Subnet.TryParse(part.Contains('/') ? part : part + "/24", out var s))
            {
                Message = $"'{part}' isn't a subnet. Use 192.168.1.0/24.";
                return;
            }
            subnets.Add(s.Value.ToString());
        }

        var site = new Site
        {
            Id = SelectedSite.Id, Name = Name.Trim(), ClientName = ClientName, Address = Address, Contact = Contact,
            Notes = Notes, Subnets = subnets, CreatedAt = SelectedSite.CreatedAt, LastVisitAt = SelectedSite.LastVisitAt,
        };
        await _repo.SaveSiteAsync(site);
        var id = site.Id;
        await _app.ReloadSitesAsync();
        _selectedSite = _app.Sites.FirstOrDefault(s => s.Id == id); // keep the form as is
        OnPropertyChanged(nameof(SelectedSite));
        Message = "Saved.";
    }

    [RelayCommand(CanExecute = nameof(HasSite))]
    private async Task DeleteSiteAsync()
    {
        if (SelectedSite is null) return;
        if (!Views.Dialog.Confirm($"Delete \"{SelectedSite.Name}\"?",
                $"Its {Devices.Count} devices and {Credentials.Count} saved passwords are deleted too. This can't be undone.",
                "Delete site", Views.DialogKind.Danger)) return;

        await _repo.DeleteSiteAsync(SelectedSite.Id);
        await _app.ReloadSitesAsync();
        SelectedSite = _app.ActiveSite;
    }

    [RelayCommand(CanExecute = nameof(HasSite))]
    private void MakeActive()
    {
        _app.ActiveSite = SelectedSite;
        Message = $"{SelectedSite?.Name} is now the active site. Scans are saved here.";
    }

    [RelayCommand]
    private async Task DeleteDeviceAsync(Device device)
    {
        await _repo.DeleteDeviceAsync(device.Id);
        Devices.Remove(device);
    }

    // ---- Vault ---------------------------------------------------------------------------

    public async Task SetUpVaultAsync(string password, string confirm)
    {
        if (password != confirm) { Message = "The two passwords don't match."; return; }
        try
        {
            IsBusy = true;
            await _vault.SetUpAsync(password);
            VaultState = Data.Vault.VaultState.Unlocked;
            Message = "Vault created. Remember the master password: it can't be recovered.";
        }
        catch (ArgumentException ex)
        {
            Message = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task UnlockVaultAsync(string password)
    {
        IsBusy = true;
        try
        {
            Message = await _vault.UnlockAsync(password) ? null : "Wrong master password.";
            VaultState = await _vault.GetStateAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void LockVault() => _vault.Lock();

    [RelayCommand]
    private async Task ChangeMasterPasswordAsync()
    {
        var current = Views.PasswordPrompt.Ask("Change master password", "Type the current master password.", confirm: false, minLength: 1);
        if (current is null) return;
        var next = Views.PasswordPrompt.Ask("Change master password",
            "Choose the new master password. It can't be recovered if you forget it.\n\nBackup files keep the password they were made with.", confirm: true);
        if (next is null) return;
        IsBusy = true;
        try
        {
            var damaged = await _vault.ChangePasswordAsync(current, next);
            if (damaged is not null) await LoadDetailAsync(SelectedSite); // the rows hold passwords encrypted with the old key
            Message = damaged switch
            {
                null => "That isn't the current master password. Nothing was changed.",
                0 => "Master password changed.",
                _ => $"Master password changed. {damaged} saved password(s) were already damaged and can't be read; save them again.",
            };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            Message = "Couldn't change it: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Saves every site, device and password to one encrypted file (for a new laptop or safe keeping).</summary>
    [RelayCommand]
    private async Task BackupVaultAsync()
    {
        var password = Views.PasswordPrompt.Ask("Back up all sites",
            "Choose a password for the backup file. It protects every saved device and app password; without it the backup can't be opened.", confirm: true);
        if (password is null) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = $"Netrix backup (*{VaultBackup.Extension})|*{VaultBackup.Extension}",
            FileName = $"netrix-backup-{DateTime.Now:yyyyMMdd-HHmm}{VaultBackup.Extension}",
            InitialDirectory = SettingsViewModel.UsbFolder() ?? "",
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            IsBusy = true;
            var (file, summary) = await Task.Run(() => _backup.CreateAsync(password));
            await System.IO.File.WriteAllBytesAsync(dialog.FileName, file);
            Message = $"Backed up {summary.Sites} site(s), {summary.Devices} device(s) and {summary.Passwords} password(s) to {dialog.FileName}. " +
                      "Keep the file and its password somewhere other than this laptop.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
        {
            Message = "Backup failed: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Merges a backup into this PC; existing sites and passwords are kept, new ones are added.</summary>
    [RelayCommand]
    private async Task RestoreVaultAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = $"Netrix backup (*{VaultBackup.Extension})|*{VaultBackup.Extension}", InitialDirectory = SettingsViewModel.UsbFolder() ?? "" };
        if (dialog.ShowDialog() != true) return;
        var password = Views.PasswordPrompt.Ask("Restore backup", "Enter the password of this backup file.", confirm: false, minLength: 1);
        if (password is null) return;
        try
        {
            IsBusy = true;
            var bytes = await System.IO.File.ReadAllBytesAsync(dialog.FileName);
            var summary = await Task.Run(() => VaultBackup.Inspect(bytes, password));
            if (!Views.Dialog.Confirm("Restore this backup?", $"It has {summary.Sites} site(s), {summary.Devices} device(s) and {summary.Passwords} password(s).\n\n" +
                                "Sites and passwords that already exist here are kept unchanged; devices are merged by MAC/IP.",
                    "Restore", Views.DialogKind.Question))
                return;
            var r = await Task.Run(() => _backup.RestoreAsync(bytes, password));
            Message = $"Restored: {r.SitesAdded} new site(s) ({r.SitesKept} already here), {r.DevicesAdded} new and {r.DevicesUpdated} updated device(s), " +
                      $"{r.PasswordsAdded} password(s) added ({r.PasswordsKept} already here).";
            await LoadAsync();
            await _app.ReloadSitesAsync(_app.ActiveSite?.Id);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            Message = "Wrong backup password, or the file is damaged.";
        }
        catch (Exception ex) when (ex is System.IO.InvalidDataException or InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
        {
            Message = "Restore failed: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---- Credentials ---------------------------------------------------------------------

    [ObservableProperty] private bool _isEditingCredential;
    [ObservableProperty] private Guid? _editingId;
    [ObservableProperty] private string _credTitle = "";
    [ObservableProperty] private KindOption _credKind = KindOptions[0];
    [ObservableProperty] private string? _credUsername;
    [ObservableProperty] private string? _credUrl;
    [ObservableProperty] private string? _credNotes;

    public string CredentialFormTitle => EditingId is null ? "Add password" : "Edit password";
    public string PasswordHint => EditingId is null ? "Password" : "Password (leave empty to keep the saved one)";

    private bool CanAddCredential() => HasSite && IsVaultUnlocked;

    [RelayCommand(CanExecute = nameof(CanAddCredential))]
    private void AddCredential()
    {
        EditingId = null;
        CredTitle = "";
        CredKind = KindOptions[0];
        CredUsername = "admin";
        CredUrl = null;
        CredNotes = null;
        IsEditingCredential = true;
        OnPropertyChanged(nameof(CredentialFormTitle));
        OnPropertyChanged(nameof(PasswordHint));
    }

    [RelayCommand]
    private void EditCredential(CredentialRow row)
    {
        if (!IsVaultUnlocked) { Message = "Unlock the vault first."; return; }
        var c = row.Credential;
        EditingId = c.Id;
        CredTitle = c.Title;
        CredKind = KindOptions.First(k => k.Kind == c.Kind);
        CredUsername = c.Username;
        CredUrl = c.Url;
        CredNotes = c.Notes;
        IsEditingCredential = true;
        OnPropertyChanged(nameof(CredentialFormTitle));
        OnPropertyChanged(nameof(PasswordHint));
    }

    [RelayCommand]
    private void CancelCredential()
    {
        IsEditingCredential = false;
        EditingId = null;
    }

    /// <summary>Called from the page with the PasswordBox value (PasswordBox can't be data-bound).</summary>
    public async Task SaveCredentialAsync(string password)
    {
        if (SelectedSite is null) return;
        if (string.IsNullOrWhiteSpace(CredTitle)) { Message = "Give the password a name (device or app)."; return; }
        if (!_vault.IsUnlocked) { Message = "The vault locked. Unlock it and try again."; return; }

        var existing = Credentials.FirstOrDefault(r => r.Credential.Id == EditingId)?.Credential;
        var credential = new Credential
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            SiteId = SelectedSite.Id,
            Title = CredTitle.Trim(),
            Kind = CredKind.Kind,
            Username = CredUsername,
            Url = CredUrl,
            Notes = CredNotes,
            EncryptedSecret = existing?.EncryptedSecret,
        };
        if (!string.IsNullOrEmpty(password))
            credential.EncryptedSecret = _vault.EncryptSecret(credential.Id, password);

        await _repo.SaveCredentialAsync(credential);
        await LoadDetailAsync(SelectedSite);
        Message = $"Saved \"{credential.Title}\".";
    }

    [RelayCommand]
    private async Task DeleteCredentialAsync(CredentialRow row)
    {
        if (!Views.Dialog.Confirm($"Delete \"{row.Title}\"?", "This saved password is removed from the vault. This can't be undone.",
                "Delete", Views.DialogKind.Danger)) return;
        await _repo.DeleteCredentialAsync(row.Credential.Id);
        Credentials.Remove(row);
    }

    [RelayCommand]
    private void CopyPassword(CredentialRow row)
    {
        if (!TryDecrypt(row, out var secret)) return;
        Message = !Shell.CopySecret(secret, TimeSpan.FromSeconds(30)) ? "Another app is using the clipboard. Try again."
            : $"Password for \"{row.Title}\" copied. The clipboard is cleared in 30 seconds.";
    }

    [RelayCommand]
    private void ToggleReveal(CredentialRow row)
    {
        if (row.IsRevealed) { Hide(row); return; }
        if (!TryDecrypt(row, out var secret)) return;
        row.DisplayPassword = secret;
        row.IsRevealed = true;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        timer.Tick += (_, _) => { timer.Stop(); Hide(row); };
        timer.Start();
    }

    private static void Hide(CredentialRow row)
    {
        row.IsRevealed = false;
        row.DisplayPassword = row.HasSecret ? CredentialRow.Mask : "—";
    }

    private bool TryDecrypt(CredentialRow row, out string secret)
    {
        secret = "";
        if (!row.HasSecret) { Message = "No password saved for this entry."; return false; }
        if (!_vault.IsUnlocked) { Message = "Unlock the vault first."; return false; }
        try
        {
            secret = _vault.DecryptSecret(row.Credential.Id, row.Credential.EncryptedSecret!);
            return true;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            Message = "This password can't be decrypted (the data is damaged).";
            return false;
        }
    }
}
