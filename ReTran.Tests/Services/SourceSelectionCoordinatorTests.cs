using ReTran_App.Core;
using ReTran_App.Services;

namespace RetranCore.Tests;

public class SourceSelectionCoordinatorTests
{
    [Fact]
    public void Persist_NormalizesSourceTriple()
    {
        FakeSettingsStore store = new(AppSettings.Default);
        SourceSelectionCoordinator coordinator = new(store);

        coordinator.Persist(new SourceSelection(true, 5, "0x10", UseHook: true, ProcessId: 42));
        Assert.True(store.State.SourceUseWindow);
        Assert.Equal(0, store.State.SourceMonitor);
        Assert.Equal("0x10", store.State.SourceHwnd);

        coordinator.Persist(new SourceSelection(false, 2, null));
        Assert.False(store.State.SourceUseWindow);
        Assert.Equal(2, store.State.SourceMonitor);
        Assert.Null(store.State.SourceHwnd);
    }

    [Fact]
    public void RestoreIfUnchanged_RestoresOnlyCurrentFailedSelection()
    {
        AppSettings before = AppSettings.Default with
        {
            SourceUseWindow = false,
            SourceMonitor = 0,
            SourceHwnd = null,
        };
        FakeSettingsStore store = new(before);
        SourceSelectionCoordinator coordinator = new(store);
        SourceSelection written = new(true, 0, "0x10");
        coordinator.Persist(written);

        Assert.Equal(SourceSelectionRestoreResult.Restored,
            coordinator.RestoreIfUnchanged(before, written));
        Assert.Equal(before.SourceUseWindow, store.State.SourceUseWindow);
        Assert.Equal(before.SourceMonitor, store.State.SourceMonitor);
        Assert.Equal(before.SourceHwnd, store.State.SourceHwnd);
    }

    [Fact]
    public void RestoreIfUnchanged_DoesNotOverwriteNewerSelection()
    {
        AppSettings before = AppSettings.Default;
        FakeSettingsStore store = new(before);
        SourceSelectionCoordinator coordinator = new(store);
        SourceSelection written = new(true, 0, "0x10");
        coordinator.Persist(written);
        store.State = store.State with { SourceUseWindow = false, SourceMonitor = 2, SourceHwnd = null };

        Assert.Equal(SourceSelectionRestoreResult.Superseded,
            coordinator.RestoreIfUnchanged(before, written));
        Assert.False(store.State.SourceUseWindow);
        Assert.Equal(2, store.State.SourceMonitor);
        Assert.Null(store.State.SourceHwnd);
    }

    [Fact]
    public void RestoreIfUnchanged_ReportsPersistenceFailure()
    {
        AppSettings before = AppSettings.Default;
        FakeSettingsStore store = new(before) { FailUpdates = true };
        SourceSelectionCoordinator coordinator = new(store);

        Assert.Equal(SourceSelectionRestoreResult.Failed,
            coordinator.RestoreIfUnchanged(before, new SourceSelection(false, 0, null)));
    }

    private sealed class FakeSettingsStore(AppSettings state) : IAppSettingsStore
    {
        public AppSettings State { get; set; } = state;
        public bool FailUpdates { get; set; }
        public event Action? Changed;

        public AppSettings Load() => State;

        public AppSettings Update(Func<AppSettings, AppSettings> update)
        {
            if (FailUpdates) throw new IOException("update failed");
            State = update(State);
            Changed?.Invoke();
            return State;
        }
    }
}
