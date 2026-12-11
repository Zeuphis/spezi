using Spezi.Core;
using Spezi.Core.Recording;
using Xunit;

namespace Spezi.Tests;

// Hardware-free: device selection, fallback, diff, backoff and debounce of the audio device switching.
public sealed class AudioDeviceSwitchingTests
{
    static AudioDeviceEntry Out(string id, bool isDefault = false) => new() { Id = id, Name = "Out " + id, IsDefault = isDefault };
    static AudioDeviceEntry Mic(string id, bool isDefault = false) => new() { Id = id, Name = "Mic " + id, IsMicrophone = true, IsDefault = isDefault };
    static AudioDeviceSelection Select(string[]? outputs = null, bool mic = false, string? micId = null, bool captureOutputs = true) =>
        new(captureOutputs, outputs ?? [], mic, micId);
    static string[] Ids(IReadOnlyList<DesiredDevice> list) => list.Select(d => d.Entry.Id).ToArray();

    [Fact]
    public void EmptySelectionFollowsTheDefaultOutput()
    {
        Assert.Equal(["a"], Ids(AudioDeviceResolver.Resolve([Out("a", true), Out("b")], Select())));
        Assert.Equal(["b"], Ids(AudioDeviceResolver.Resolve([Out("a"), Out("b", true)], Select())));
    }

    [Fact]
    public void ChosenOutputWinsOverTheDefault()
    {
        Assert.Equal(["b"], Ids(AudioDeviceResolver.Resolve([Out("a", true), Out("b")], Select(["b"]))));
    }

    [Fact]
    public void MissingChosenOutputFallsBackToDefaultAndReturnsByIdWhenBack()
    {
        var selection = Select(["headset"]);
        Assert.Equal(["speakers"], Ids(AudioDeviceResolver.Resolve([Out("speakers", true)], selection)));
        Assert.Equal(["headset"], Ids(AudioDeviceResolver.Resolve([Out("speakers", true), Out("headset")], selection)));
    }

    [Fact]
    public void OutputsOffMeansNoOutputSlot()
    {
        Assert.Empty(AudioDeviceResolver.Resolve([Out("a", true)], Select(captureOutputs: false)));
    }

    [Fact]
    public void MicrophoneFollowsDefaultFallsBackAndReturns()
    {
        var selection = Select(mic: true, micId: "usb");
        Assert.Equal(["onboard"], Ids(AudioDeviceResolver.Resolve([Mic("onboard", true)], selection)));
        Assert.Equal(["usb"], Ids(AudioDeviceResolver.Resolve([Mic("onboard", true), Mic("usb")], selection)));
        Assert.Empty(AudioDeviceResolver.Resolve([Out("a", true)], Select(mic: true, micId: "usb", captureOutputs: false)));
        Assert.Equal(["new"], Ids(AudioDeviceResolver.Resolve([Mic("new", true)], Select(mic: true))));
    }

    [Fact]
    public void MicrophoneOffNeverAddsOne()
    {
        Assert.Empty(AudioDeviceResolver.Resolve([Mic("m", true)], Select(captureOutputs: false)));
    }

    [Fact]
    public void DiffTouchesOnlyWhatChanged()
    {
        var desired = AudioDeviceResolver.Resolve([Out("b", true), Mic("m", true)], Select(mic: true));
        var (add, remove) = AudioDeviceResolver.Diff([("a", false), ("m", false)], desired);
        Assert.Equal(["b"], Ids(add));
        Assert.Equal(["a"], remove);
    }

    [Fact]
    public void DiffWithNoChangeDoesNothing()
    {
        var desired = AudioDeviceResolver.Resolve([Out("a", true)], Select());
        var (add, remove) = AudioDeviceResolver.Diff([("a", false)], desired);
        Assert.Empty(add);
        Assert.Empty(remove);
    }

    [Fact]
    public void FaultedSlotIsRebuiltOnTheSameDevice()
    {
        var desired = AudioDeviceResolver.Resolve([Out("a", true)], Select());
        var (add, remove) = AudioDeviceResolver.Diff([("a", true)], desired);
        Assert.Equal(["a"], Ids(add));
        Assert.Equal(["a"], remove);
    }

    [Fact]
    public void DeviceGoneWithoutReplacementOnlyRemoves()
    {
        var (add, remove) = AudioDeviceResolver.Diff([("a", false)], AudioDeviceResolver.Resolve([], Select()));
        Assert.Empty(add);
        Assert.Equal(["a"], remove);
    }

    [Fact]
    public void BackoffIsBoundedAndGrows()
    {
        Assert.Null(RebindBackoff.Delay(0));
        var delays = Enumerable.Range(1, 6).Select(i => RebindBackoff.Delay(i)!.Value).ToArray();
        Assert.Equal(delays.OrderBy(d => d), delays);
        Assert.Equal(TimeSpan.FromSeconds(1), delays[0]);
        Assert.Equal(TimeSpan.FromSeconds(30), delays[^1]);
        Assert.Null(RebindBackoff.Delay(7));
    }

    [Fact]
    public void DebouncerCoalescesABurstIntoOneCall()
    {
        var calls = 0;
        using var done = new ManualResetEventSlim();
        using var debouncer = new Debouncer(TimeSpan.FromMilliseconds(80), () => { Interlocked.Increment(ref calls); done.Set(); });
        for (var i = 0; i < 20; i++) { debouncer.Trigger(); Thread.Sleep(5); }
        Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
        Thread.Sleep(300);
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Fact]
    public void DebouncerWaitsForQuietAndFiresAgainForALaterBurst()
    {
        var calls = 0;
        using var first = new ManualResetEventSlim();
        using var debouncer = new Debouncer(TimeSpan.FromMilliseconds(60), () => { if (Interlocked.Increment(ref calls) == 1) first.Set(); });
        debouncer.Trigger();
        Assert.True(first.Wait(TimeSpan.FromSeconds(5)));
        debouncer.Trigger();
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 2, TimeSpan.FromSeconds(5));
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public void DebouncerSurvivesAThrowingAction()
    {
        using var ran = new ManualResetEventSlim();
        using var debouncer = new Debouncer(TimeSpan.FromMilliseconds(20), () => { ran.Set(); throw new InvalidOperationException("boom"); });
        debouncer.Trigger();
        Assert.True(ran.Wait(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void DisposedDebouncerNeverFires()
    {
        var calls = 0;
        var debouncer = new Debouncer(TimeSpan.FromMilliseconds(30), () => Interlocked.Increment(ref calls));
        debouncer.Trigger();
        debouncer.Dispose();
        debouncer.Trigger();
        Thread.Sleep(200);
        Assert.Equal(0, Volatile.Read(ref calls));
    }
}
