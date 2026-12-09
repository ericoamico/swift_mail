using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Interfaces;
using SwiftMail.Infrastructure;
using SwiftMail.Infrastructure.Imap;

namespace SwiftMail.Tests.Unit;

/// <summary>The real infrastructure container, as the app builds it, must shut down cleanly.</summary>
public class ServiceContainerTests
{
    private sealed class NoBrowser : IBrowserLauncher { public void Open(Uri uri) { } }

    private sealed class NoNotifications : INotificationService
    {
        public void NotifyNewMail(Account account, IReadOnlyList<Message> messages) { }
        public void NotifyInfo(string title, string text) { }
        public void NotifyError(string title, string text) { }
    }

    private static ServiceProvider Build(TestDatabase t)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSwiftMailInfrastructure(t.Paths);
        services.AddSingleton<ISecretProtector>(new TestSecretProtector());
        services.AddSingleton<IBrowserLauncher, NoBrowser>();
        services.AddSingleton<INotificationService, NoNotifications>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Container_WithSyncRunning_DisposesAsynchronously()
    {
        await using var t = await TestDatabase.CreateAsync();
        var sp = Build(t);
        var sync = sp.GetRequiredService<ISyncService>();
        _ = sp.GetRequiredService<ImapSessionPool>();
        sync.Start();
        var dispose = sp.DisposeAsync().AsTask();
        Assert.Same(dispose, await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(10))));
        await dispose;
    }

    [Fact]
    public async Task SynchronousDispose_IsNotSupported_SoTheAppMustUseDisposeAsync()
    {
        // Regression: the app called ServiceProvider.Dispose() on exit and showed
        // "'SyncService' type only implements IAsyncDisposable".
        await using var t = await TestDatabase.CreateAsync();
        var sp = Build(t);
        _ = sp.GetRequiredService<ISyncService>();
        Assert.Throws<InvalidOperationException>(() => sp.Dispose());
        await sp.DisposeAsync();
    }
}
