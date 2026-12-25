using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Enumeration.Pnp;
using Windows.Devices.Radios;

namespace DeskShelf;

/// <summary><see cref="Also"/> is the same device's other entries: Windows lists classic and low-energy apart.</summary>
internal sealed record BtDevice(string Id, string Name, bool Connected, int? Battery, IReadOnlyList<string>? Also = null);

/// <summary><see cref="On"/> is null on a computer with no Bluetooth.</summary>
internal sealed record BtState(bool? On, IReadOnlyList<BtDevice> Paired);

internal enum BtStep { ShowPin, MatchPin, EnterPin }

/// <summary>Something the person must read, agree to or type before a device can pair.</summary>
internal sealed record BtAsk(BtStep Step, string Pin);

/// <summary>
/// Windows' own Bluetooth, the same calls its Settings page makes. Device names are shown and never
/// logged. The members can be replaced, so tests never touch the computer's radio.
/// </summary>
internal static class BluetoothDevices
{
    public static Func<Task<BtState>> Read = ReadReal;
    public static Func<bool, Task<bool>> Turn = TurnReal;
    /// <summary>Lists devices waiting to be paired, again each time the list changes, until disposed.</summary>
    public static Func<Action<IReadOnlyList<BtDevice>>, IDisposable> Search = seen => new Watch(seen);
    /// <summary>Pairs one device. The answer to an ask is what was typed or "" for yes, and null for no.
    /// Once the token is cancelled nothing more is accepted.</summary>
    public static Func<string, Func<BtAsk, Task<string?>>, CancellationToken, Task<bool>> Pair = PairReal;
    public static Func<BtDevice, Task<bool>> Remove = RemoveReal;
    public static Action OpenSettings = () =>
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); }
        catch (Exception e) { Log.Write($"launch failed: {e.GetType().Name} {e.HResult:X8}"); }
    };

    /// <summary>Anyone nearby chooses what their device is called, so it is one short plain line here.</summary>
    internal static string Clean(string name, int most = 60)
    {
        var plain = new System.Text.StringBuilder();
        foreach (var rune in name.EnumerateRunes()) // a lone half of a character comes out as the "unknown" mark
        {
            var kind = System.Text.Rune.GetUnicodeCategory(rune);
            var gap = System.Text.Rune.IsWhiteSpace(rune) || System.Text.Rune.IsControl(rune)
                || kind is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator;
            if (!gap) plain.Append(rune.ToString());
            else if (plain.Length > 0 && plain[^1] != ' ') plain.Append(' ');
        }
        var text = plain.ToString().TrimEnd();
        if (text.Length <= most) return text;
        return text[..(char.IsHighSurrogate(text[most - 1]) ? most - 1 : most)] + "…";
    }

    // What Windows gives a device it has not placed in a box of its own.
    private static readonly Guid NoBox = new("00000000-0000-0000-ffff-ffffffffffff");

    private static Guid? Box(IReadOnlyDictionary<string, object> properties) =>
        properties.TryGetValue(Container, out var value) && value is Guid id && id != Guid.Empty && id != NoBox ? id : null;

    private const string Connected = "System.Devices.Aep.IsConnected";
    private const string Container = "System.Devices.Aep.ContainerId";
    private const string Charge = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2"; // what Settings shows as battery

    private static string[] Selectors(bool paired) => new[]
    {
        BluetoothDevice.GetDeviceSelectorFromPairingState(paired),
        BluetoothLEDevice.GetDeviceSelectorFromPairingState(paired)
    };

    private static async Task<Radio?> Adapter() =>
        (await Radio.GetRadiosAsync()).FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);

    private static async Task<BtState> ReadReal()
    {
        if (await Adapter() is not { } radio) return new BtState(null, Array.Empty<BtDevice>());
        // By the box Windows keeps each physical device in: two devices may share a name.
        var found = new Dictionary<string, (BtDevice Device, Guid? Box)>(StringComparer.OrdinalIgnoreCase);
        var entries = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var selector in Selectors(paired: true))
            foreach (var d in await DeviceInformation.FindAllAsync(selector, new[] { Connected, Container }, DeviceInformationKind.AssociationEndpoint))
            {
                var box = Box(d.Properties);
                var key = box?.ToString() ?? d.Id;
                // An entry with no name of its own still counts: it is removed with the rest.
                if (!entries.TryGetValue(key, out var ids)) entries[key] = ids = new();
                ids.Add(d.Id);
                if (d.Properties.TryGetValue(Connected, out var c) && c is true) live.Add(key);
                if (Clean(d.Name) is { Length: > 0 } name) found.TryAdd(key, (new BtDevice(d.Id, name, false, null), box));
            }
        foreach (var (key, (device, box)) in found.ToList())
            found[key] = (device with { Connected = live.Contains(key), Also = entries[key].Where(id => id != device.Id).ToList() }, box);
        var charges = await Charges(found.Values.Where(f => f.Device.Connected && f.Box is not null).Select(f => f.Box!.Value).ToList());
        var paired = found.Values
            .Select(f => f.Box is { } box && f.Device.Connected && charges.TryGetValue(box, out var left) ? f.Device with { Battery = left } : f.Device)
            .OrderByDescending(d => d.Connected).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        return new BtState(radio.State == RadioState.On, paired);
    }

    private static Dictionary<Guid, int> _charges = new();
    private static long _chargedAt;

    private static HashSet<Guid> _askedFor = new();

    // Every device on the computer has to be asked, so not often: again when something new connects.
    private static async Task<Dictionary<Guid, int>> Charges(List<Guid> wanted)
    {
        if (wanted.Count == 0) return new();
        if (_chargedAt != 0 && Environment.TickCount64 - _chargedAt < 60_000 && wanted.All(_askedFor.Contains)) return _charges;
        try
        {
            var charges = new Dictionary<Guid, int>();
            foreach (var node in await PnpObject.FindAllAsync(PnpObjectType.Device, new[] { Charge, "System.Devices.ContainerId" }))
                if (node.Properties.TryGetValue(Charge, out var value) && value is byte left && left <= 100
                    && node.Properties.TryGetValue("System.Devices.ContainerId", out var box) && box is Guid id)
                    charges[id] = charges.TryGetValue(id, out var lower) ? Math.Min(lower, left) : left;
            (_charges, _chargedAt, _askedFor) = (charges, Environment.TickCount64, wanted.ToHashSet());
        }
        // Battery is an extra: without it the devices are still listed.
        catch (Exception e)
        {
            Log.Write($"bluetooth battery: {e.GetType().Name} {e.HResult:X8}");
            // Old figures are not passed off as current, and it is not asked again for a minute.
            (_charges, _chargedAt, _askedFor) = (new(), Environment.TickCount64, wanted.ToHashSet());
        }
        return _charges;
    }

    private static async Task<bool> TurnReal(bool on)
    {
        if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed || await Adapter() is not { } radio) return false;
        return await radio.SetStateAsync(on ? RadioState.On : RadioState.Off) == RadioAccessStatus.Allowed;
    }

    private static async Task<bool> PairReal(string id, Func<BtAsk, Task<string?>> ask, CancellationToken closed)
    {
        var device = await DeviceInformation.CreateFromIdAsync(id, Array.Empty<string>(), DeviceInformationKind.AssociationEndpoint);
        var custom = device.Pairing.Custom;
        async void Requested(DeviceInformationCustomPairing sender, DevicePairingRequestedEventArgs e)
        {
            var deferral = e.GetDeferral();
            try
            {
                // Only the device that was picked, and nothing once the person has closed the panel.
                if (e.DeviceInformation.Id != id || closed.IsCancellationRequested) return;
                switch (e.PairingKind)
                {
                    // Nothing to compare: picking the device was the yes.
                    case DevicePairingKinds.ConfirmOnly: e.Accept(); break;
                    case DevicePairingKinds.DisplayPin:
                        _ = ask(new BtAsk(BtStep.ShowPin, e.Pin));
                        if (!closed.IsCancellationRequested) e.Accept();
                        break;
                    case DevicePairingKinds.ConfirmPinMatch:
                        if (await ask(new BtAsk(BtStep.MatchPin, e.Pin)) is not null && !closed.IsCancellationRequested) e.Accept();
                        break;
                    case DevicePairingKinds.ProvidePin:
                        if (await ask(new BtAsk(BtStep.EnterPin, "")) is { Length: > 0 } pin && !closed.IsCancellationRequested) e.Accept(pin);
                        break;
                }
            }
            catch (Exception x) { Log.Write($"pairing: {x.GetType().Name} {x.HResult:X8}"); }
            finally { deferral.Complete(); } // completing without accepting turns the request down
        }
        custom.PairingRequested += Requested;
        try
        {
            var result = await custom.PairAsync(DevicePairingKinds.ConfirmOnly | DevicePairingKinds.DisplayPin
                | DevicePairingKinds.ConfirmPinMatch | DevicePairingKinds.ProvidePin).AsTask(closed);
            return result.Status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired;
        }
        finally { custom.PairingRequested -= Requested; }
    }

    private static async Task<bool> RemoveReal(BtDevice chosen)
    {
        var removed = true;
        foreach (var id in (chosen.Also ?? Array.Empty<string>()).Prepend(chosen.Id))
        {
            try
            {
                var device = await DeviceInformation.CreateFromIdAsync(id, Array.Empty<string>(), DeviceInformationKind.AssociationEndpoint);
                var result = await device.Pairing.UnpairAsync();
                removed &= result.Status is DeviceUnpairingResultStatus.Unpaired or DeviceUnpairingResultStatus.AlreadyUnpaired;
            }
            catch (Exception e)
            {
                Log.Write($"bluetooth: {e.GetType().Name} {e.HResult:X8}");
                removed = false;
            }
        }
        _chargedAt = 0;
        return removed;
    }

    private sealed class Watch : IDisposable
    {
        private readonly Dictionary<string, DeviceInformation> _seen = new();
        private readonly List<DeviceWatcher> _watchers = new();
        private readonly Action<IReadOnlyList<BtDevice>> _tell;
        private volatile bool _done;

        public Watch(Action<IReadOnlyList<BtDevice>> tell)
        {
            _tell = tell;
            try
            {
                foreach (var selector in Selectors(paired: false))
                {
                    var watcher = DeviceInformation.CreateWatcher(selector, new[] { Container }, DeviceInformationKind.AssociationEndpoint);
                    watcher.Added += (_, d) => Keep(() => _seen[d.Id] = d);
                    watcher.Updated += (_, u) => Keep(() => { if (_seen.TryGetValue(u.Id, out var d)) d.Update(u); });
                    watcher.Removed += (_, u) => Keep(() => _seen.Remove(u.Id));
                    _watchers.Add(watcher);
                    watcher.Start();
                }
            }
            catch
            {
                Dispose(); // one may already be looking
                throw;
            }
        }

        private void Keep(Action change)
        {
            lock (_seen) // told inside, so an older list cannot arrive after a newer one
            {
                if (_done) return;
                change();
                _tell(_seen.Values.Where(d => d.Pairing.CanPair && Clean(d.Name).Length > 0)
                    .GroupBy(d => Box(d.Properties)?.ToString() ?? d.Id)
                    .Select(g => new BtDevice(g.First().Id, Clean(g.First().Name), false, null)).Take(100).ToList());
            }
        }

        public void Dispose()
        {
            _done = true;
            foreach (var watcher in _watchers)
                if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted) watcher.Stop();
        }
    }
}
