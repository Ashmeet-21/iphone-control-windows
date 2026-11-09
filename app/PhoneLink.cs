// Battery level and music controls, read from the iPhone over Bluetooth.
// These don't need the keyboard/mouse controller and should keep working while the phone is locked.
using System;
using System.Text;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

static class PhoneLink
{
    static readonly Guid BatteryService = new Guid("0000180f-0000-1000-8000-00805f9b34fb");
    static readonly Guid BatteryLevel = new Guid("00002a19-0000-1000-8000-00805f9b34fb");
    static readonly Guid MediaService = new Guid("89D3502B-0F36-433A-8EF4-C502AD55F8DC");
    static readonly Guid MediaRemote = new Guid("9B3C81D8-57B1-4A8A-B8DF-0E56F7CA51C2");
    static readonly Guid MediaUpdate = new Guid("2F7CABCE-808D-411F-9A0C-BB92BA96C102");

    // Kept in fields so they aren't garbage collected while subscribed.
    static GattDeviceService batterySvc, mediaSvc;
    static GattCharacteristic batteryChar, remote, update;

    public static volatile int Battery = -1;
    public static volatile bool Playing;
    static volatile string artist = "", title = "";

    public static string NowPlaying
    {
        get {
            string t = title, a = artist;
            if (string.IsNullOrEmpty(t)) return "Nothing playing";
            return string.IsNullOrEmpty(a) ? t : t + " - " + a;
        }
    }

    static byte[] Read(IBuffer b)
    {
        var bytes = new byte[b.Length];
        DataReader.FromBuffer(b).ReadBytes(bytes);
        return bytes;
    }

    static IBuffer Buf(params byte[] b)
    {
        var w = new DataWriter();
        w.WriteBytes(b);
        return w.DetachBuffer();
    }

    static async Task<GattCharacteristic> Find(GattDeviceService svc, Guid id)
    {
        var r = await svc.GetCharacteristicsForUuidAsync(id, BluetoothCacheMode.Uncached);
        return r.Status == GattCommunicationStatus.Success && r.Characteristics.Count > 0 ? r.Characteristics[0] : null;
    }

    public static void Stop()
    {
        Battery = -1; Playing = false; title = ""; artist = "";
        try { if (batterySvc != null) batterySvc.Dispose(); } catch { }
        try { if (mediaSvc != null) mediaSvc.Dispose(); } catch { }
        batterySvc = mediaSvc = null; batteryChar = remote = update = null;
    }

    public static async Task Start(BluetoothLEDevice device)
    {
        try { await StartBattery(device); }
        catch (Exception ex) { App.Log("battery failed: " + ex.Message); }
        try { await StartMedia(device); }
        catch (Exception ex) { App.Log("media failed: " + ex.Message); }
    }

    static async Task StartBattery(BluetoothLEDevice device)
    {
        var s = await device.GetGattServicesForUuidAsync(BatteryService, BluetoothCacheMode.Uncached);
        App.Log("battery service: " + s.Status + " count=" + s.Services.Count);
        if (s.Status != GattCommunicationStatus.Success || s.Services.Count == 0) return;
        batterySvc = s.Services[0];
        batteryChar = await Find(batterySvc, BatteryLevel);
        if (batteryChar == null) return;
        var v = await batteryChar.ReadValueAsync(BluetoothCacheMode.Uncached);
        if (v.Status == GattCommunicationStatus.Success) { var b = Read(v.Value); if (b.Length > 0) Battery = b[0]; }
        batteryChar.ValueChanged += (c, a) => { var b = Read(a.CharacteristicValue); if (b.Length > 0) Battery = b[0]; };
        await batteryChar.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify);
    }

    static async Task StartMedia(BluetoothLEDevice device)
    {
        var s = await device.GetGattServicesForUuidAsync(MediaService, BluetoothCacheMode.Uncached);
        App.Log("media service: " + s.Status + " count=" + s.Services.Count);
        if (s.Status != GattCommunicationStatus.Success || s.Services.Count == 0) return;
        mediaSvc = s.Services[0];
        remote = await Find(mediaSvc, MediaRemote);
        update = await Find(mediaSvc, MediaUpdate);
        if (remote == null || update == null) return;
        update.ValueChanged += (c, a) => OnUpdate(Read(a.CharacteristicValue));
        var st = await update.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify);
        App.Log("media subscribe: " + st);
        await update.WriteValueAsync(Buf(0, 1), GattWriteOption.WriteWithResponse);       // player: playback info
        await update.WriteValueAsync(Buf(2, 0, 2), GattWriteOption.WriteWithResponse);    // track: artist, title
    }

    // Format: entity, attribute, flags, UTF-8 value.
    static void OnUpdate(byte[] b)
    {
        if (b.Length < 3) return;
        string value = Encoding.UTF8.GetString(b, 3, b.Length - 3);
        if (b[0] == 2 && b[1] == 0) artist = value;
        else if (b[0] == 2 && b[1] == 2) title = value;
        else if (b[0] == 0 && b[1] == 1) Playing = value.StartsWith("1");
    }

    // 2 = play/pause, 3 = next, 4 = previous
    public static void Command(byte command)
    {
        var c = remote;
        if (c == null) return;
        Task.Run(async () => {
            try { await c.WriteValueAsync(Buf(command), GattWriteOption.WriteWithResponse); }
            catch (Exception ex) { App.Log("media command failed: " + ex.Message); }
        });
    }
}
