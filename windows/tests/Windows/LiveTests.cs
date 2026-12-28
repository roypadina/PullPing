using System.Windows.Controls;
using PullPing.App;

namespace PullPing.Tests;

public sealed class LiveTests
{
    private sealed class Model : IChanges
    {
        public string Text = "a";
        public int Other;
        public event Action? Changed;
        public void Raise() => Changed?.Invoke();
    }

    [Fact]
    public async Task ASectionIsBuiltAgainOnlyWhenItsOwnSnapshotChanged()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            var (model, built) = (new Model(), 0);
            var live = new Live<string>(model, () => model.Text, t => { built++; return new TextBlock { Text = t }; });
            using var source = new System.Windows.Interop.HwndSource(0, unchecked((int)0x80000000), 0, -32000, -32000, "t", 0) { RootVisual = live };
            await live.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert.Equal(1, built);
            model.Other++;
            model.Raise();
            await live.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert.Equal(1, built);
            model.Text = "b";
            model.Raise();
            model.Raise();
            await live.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert.Equal(2, built);
            Assert.Equal("b", ((TextBlock)live.Content).Text);
        });
    }
}
