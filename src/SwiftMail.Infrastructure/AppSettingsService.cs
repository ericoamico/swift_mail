using System.Text.Json;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;

namespace SwiftMail.Infrastructure;

public sealed class AppSettingsService(ISettingsStore store) : IAppSettingsService
{
    private const string Key = "app.settings";
    public AppSettings Current { get; private set; } = new();
    public event EventHandler? Changed;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        var json = await store.GetAsync(Key, ct);
        if (string.IsNullOrWhiteSpace(json)) return;
        try { Current = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings(); }
        catch (JsonException) { Current = new AppSettings(); }
    }

    public async Task SaveAsync(CancellationToken ct = default)
    {
        await store.SetAsync(Key, JsonSerializer.Serialize(Current), ct);
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
