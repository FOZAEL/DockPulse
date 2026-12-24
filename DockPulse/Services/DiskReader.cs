using System;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DockPulse.Services;

/// <summary>
/// Asks Windows about the physical disks. Every query opens the disk without read or write access,
/// so it works without administrator rights and can't change anything.
/// </summary>
internal static class DiskReader
{
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint IoctlStoragePredictFailure = 0x002D1100;
    private const uint IoctlDiskGetDriveGeometryEx = 0x000700A0;
    private const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000;

    private const int StorageDeviceProperty = 0;
    private const int StorageDeviceSeekPenaltyProperty = 7;
    private const int StorageDeviceProtocolSpecificProperty = 50;
    private const int StorageDeviceTemperatureProperty = 52;

    private const int BusTypeVirtual = 14;
    private const int BusTypeFileBackedVirtual = 15;
    private const int BusTypeNvme = 17;

    private const int SmartLogSize = 512;
    private const int MaxNameLength = 24;

    /// <summary>The number of the physical disk a drive ("C:") is on, or null for a drive that isn't on one.</summary>
    public static int? GetDiskNumber(string drive)
    {
        using var volume = Open($@"\\.\{drive}");
        byte[] output = new byte[1024];
        return !volume.IsInvalid && Control(volume, IoctlVolumeGetVolumeDiskExtents, [], output) >= 32
            ? BitConverter.ToInt32(output, 8)
            : null;
    }

    /// <param name="number">Windows' number of the disk.</param>
    /// <param name="previous">The last reading. A hard disk that is asleep keeps it, so it isn't woken up.</param>
    /// <returns>Null for virtual disks and disks that don't answer.</returns>
    public static PcDisk? Read(int number, PcDisk? previous)
    {
        using var disk = Open(string.Create(CultureInfo.InvariantCulture, $@"\\.\PhysicalDrive{number}"));
        if (disk.IsInvalid)
        {
            return null;
        }

        if (previous is not null && GetDevicePowerState(disk, out bool awake) && !awake)
        {
            return previous;
        }

        byte[] device = new byte[1024];
        if (Query(disk, StorageDeviceProperty, device) < 32)
        {
            return null;
        }

        int bus = BitConverter.ToInt32(device, 28);
        if (bus is BusTypeVirtual or BusTypeFileBackedVirtual)
        {
            return null;
        }

        byte[] seek = new byte[12];
        string kind = bus == BusTypeNvme ? "SSD"
            : Query(disk, StorageDeviceSeekPenaltyProperty, seek) < 9 ? "Disk"
            : seek[8] == 0 ? "SSD" : "Hard disk";

        byte[] geometry = new byte[256];
        long size = Control(disk, IoctlDiskGetDriveGeometryEx, [], geometry) >= 32 ? BitConverter.ToInt64(geometry, 24) : 0;

        byte[] failure = new byte[516];
        bool? healthy = Control(disk, IoctlStoragePredictFailure, [], failure) >= 4 ? BitConverter.ToInt32(failure, 0) == 0 : null;

        var result = new PcDisk(
            number,
            GetName(ReadText(device, 12), ReadText(device, 16)),
            FormatDiskSize(size),
            kind,
            healthy,
            ReadTemperature(disk),
            null,
            null,
            null,
            null);
        return bus == BusTypeNvme && ReadSmartLog(disk) is { } log ? ApplySmartLog(result, log) : result;
    }

    /// <summary>Turns "WD PC SN8000S SDEQNRG-2T00-1002" into "WD PC SN8000S": no part numbers and no size.</summary>
    internal static string GetName(string vendor, string product)
    {
        string text = product.Replace('_', ' ');
        bool isRealVendor = vendor.Length > 0 && vendor.ToUpperInvariant() is not ("NVME" or "ATA" or "USB");
        if (isRealVendor && !text.StartsWith(vendor, StringComparison.OrdinalIgnoreCase))
        {
            text = $"{vendor} {text}";
        }

        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count > 1 && IsSize(words[^1]))
        {
            words.RemoveAt(words.Count - 1);
        }

        if (words.Count > 0 && words[^1].IndexOf('-') is > 0 and var dash && words[^1].Any(char.IsAsciiDigit))
        {
            if (words.Count > 2)
            {
                words.RemoveAt(words.Count - 1);
            }
            else
            {
                words[^1] = words[^1][..dash];
            }
        }

        while (words.Count > 1 && words.Sum(w => w.Length + 1) - 1 > MaxNameLength)
        {
            words.RemoveAt(words.Count - 1);
        }

        string name = string.Join(' ', words);
        return name.Length == 0 ? "Disk" : name.Length <= MaxNameLength ? name : name[..MaxNameLength];
    }

    private static bool IsSize(string word) =>
        word.Length > 2 &&
        (word.EndsWith("GB", StringComparison.OrdinalIgnoreCase) || word.EndsWith("TB", StringComparison.OrdinalIgnoreCase)) &&
        double.TryParse(word[..^2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _);

    /// <summary>The size on the box: disk makers count 1000 GB as 1 TB.</summary>
    internal static string FormatDiskSize(long bytes)
    {
        double gb = bytes / 1e9;
        return gb < 1 ? string.Empty
            : gb < 1000 ? string.Create(CultureInfo.InvariantCulture, $"{gb:0} GB")
            : string.Create(CultureInfo.InvariantCulture, $"{Math.Floor(gb / 100) / 10:0.#} TB");
    }

    /// <summary>Adds the details of an NVMe health log; a log without a real temperature is an empty answer.</summary>
    internal static PcDisk ApplySmartLog(PcDisk disk, byte[] log)
    {
        int temperature = BitConverter.ToUInt16(log, 1) - 273;
        if (temperature is < -60 or > 150)
        {
            return disk;
        }

        // Bit 1 only says that the disk is hot right now, which its temperature shows already
        bool warning = (log[0] & ~0x02) != 0;
        return disk with
        {
            Healthy = disk.Healthy != false && !warning,
            Temperature = temperature,
            LifeLeft = Math.Max(0, 100 - log[5]),
            WrittenTb = BitConverter.ToUInt64(log, 48) * 512_000d / 1e12,
            Hours = (long)BitConverter.ToUInt64(log, 128),
            Errors = (long)BitConverter.ToUInt64(log, 160),
        };
    }

    private static byte[]? ReadSmartLog(SafeFileHandle disk)
    {
        // Some disks only answer for the whole disk, others only for "any" part of it
        foreach (uint part in (uint[])[0xFFFFFFFF, 0])
        {
            byte[] input = new byte[48 + SmartLogSize], output = new byte[48 + SmartLogSize];
            BitConverter.TryWriteBytes(input.AsSpan(0), StorageDeviceProtocolSpecificProperty);
            BitConverter.TryWriteBytes(input.AsSpan(8), 3); // NVMe
            BitConverter.TryWriteBytes(input.AsSpan(12), 2); // a log page
            BitConverter.TryWriteBytes(input.AsSpan(16), 2); // the SMART / health log
            BitConverter.TryWriteBytes(input.AsSpan(20), part);
            BitConverter.TryWriteBytes(input.AsSpan(24), 40);
            BitConverter.TryWriteBytes(input.AsSpan(28), SmartLogSize);
            if (Control(disk, IoctlStorageQueryProperty, input, output) == output.Length)
            {
                return output[48..];
            }
        }

        return null;
    }

    private static int? ReadTemperature(SafeFileHandle disk)
    {
        byte[] output = new byte[1024];
        if (Query(disk, StorageDeviceTemperatureProperty, output) < 28 || BitConverter.ToUInt16(output, 12) == 0)
        {
            return null;
        }

        int temperature = BitConverter.ToInt16(output, 26);
        return temperature is > -60 and < 150 and not 0 ? temperature : null;
    }

    private static string ReadText(byte[] descriptor, int position)
    {
        int start = BitConverter.ToInt32(descriptor, position);
        if (start <= 0 || start >= descriptor.Length)
        {
            return string.Empty;
        }

        int end = Array.IndexOf(descriptor, (byte)0, start);
        return Encoding.ASCII.GetString(descriptor, start, (end < 0 ? descriptor.Length : end) - start).Trim();
    }

    private static int Query(SafeFileHandle disk, int property, byte[] output)
    {
        byte[] input = new byte[12];
        BitConverter.TryWriteBytes(input, property);
        return Control(disk, IoctlStorageQueryProperty, input, output);
    }

    /// <returns>How many bytes the disk answered, 0 when it doesn't know the question.</returns>
    private static int Control(SafeFileHandle handle, uint code, byte[] input, byte[] output) =>
        DeviceIoControl(handle, code, input, input.Length, output, output.Length, out int returned, 0) ? returned : 0;

    private static SafeFileHandle Open(string path)
    {
        const uint shareReadWrite = 3, openExisting = 3;
        return CreateFileW(path, 0, shareReadWrite, 0, openExisting, 0, 0);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        nint securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        nint templateFile);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint controlCode,
        [In] byte[] input,
        int inputLength,
        [Out] byte[] output,
        int outputLength,
        out int bytesReturned,
        nint overlapped);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDevicePowerState(SafeFileHandle device, [MarshalAs(UnmanagedType.Bool)] out bool on);
}
