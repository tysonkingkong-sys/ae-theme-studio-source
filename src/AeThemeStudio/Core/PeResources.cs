using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace AeThemeStudio.Core;

/// <summary>Reads and replaces named resources in a PE file (DLL/EXE) through the Win32 resource APIs.</summary>
public static class PeResources
{
    public sealed record Resource(string Type, string Name, ushort Language, byte[] Data);

    /// <summary>Reads resources of a string type (e.g. "PNG") whose names pass the filter.</summary>
    public static List<Resource> Read(string file, string type, Func<string, bool> nameFilter)
    {
        var result = new List<Resource>();
        var module = LoadLibraryEx(file, IntPtr.Zero, LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_IMAGE_RESOURCE);
        if (module == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Couldn't open {Path.GetFileName(file)}");
        var typePtr = Marshal.StringToHGlobalUni(type);
        try
        {
            var names = new List<string>();
            EnumResourceNames(module, typePtr, (_, _, name, _) =>
            {
                var n = Id(name);
                if (nameFilter(n)) names.Add(n);
                return true;
            }, IntPtr.Zero);

            foreach (var name in names)
            {
                var namePtr = Marshal.StringToHGlobalUni(name);
                try
                {
                    var langs = new List<ushort>();
                    EnumResourceLanguages(module, typePtr, namePtr, (_, _, _, lang, _) =>
                    {
                        langs.Add(lang);
                        return true;
                    }, IntPtr.Zero);

                    foreach (var lang in langs)
                    {
                        var handle = FindResourceEx(module, typePtr, namePtr, lang);
                        if (handle == IntPtr.Zero) continue;
                        var size = (int)SizeofResource(module, handle);
                        var data = new byte[size];
                        Marshal.Copy(LockResource(LoadResource(module, handle)), data, 0, size);
                        result.Add(new Resource(type, name, lang, data));
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(namePtr);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(typePtr);
            FreeLibrary(module);
        }
        return result;
    }

    /// <summary>Replaces existing resources in place (same type/name/language). The file is rewritten by Windows.</summary>
    public static void Update(string file, IEnumerable<Resource> resources)
    {
        var handle = BeginUpdateResource(file, false);
        if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "BeginUpdateResource failed");
        var ok = false;
        try
        {
            foreach (var r in resources)
            {
                var typePtr = Marshal.StringToHGlobalUni(r.Type);
                var namePtr = Marshal.StringToHGlobalUni(r.Name);
                try
                {
                    if (!UpdateResource(handle, typePtr, namePtr, r.Language, r.Data, (uint)r.Data.Length))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), $"UpdateResource failed for {r.Name}");
                }
                finally
                {
                    Marshal.FreeHGlobal(typePtr);
                    Marshal.FreeHGlobal(namePtr);
                }
            }
            ok = true;
        }
        finally
        {
            if (!EndUpdateResource(handle, !ok) && ok)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "EndUpdateResource failed");
        }
    }

    /// <summary>True if Windows can map the file as a DLL image (without running any of its code).</summary>
    public static bool CanMapAsImage(string file)
    {
        var module = LoadLibraryEx(file, IntPtr.Zero, DONT_RESOLVE_DLL_REFERENCES);
        if (module == IntPtr.Zero) return false;
        FreeLibrary(module);
        return true;
    }

    public sealed record Section(string Name, uint VirtualAddress, uint VirtualSize, uint RawPointer, uint RawSize);

    public static List<Section> ReadSections(string file)
    {
        using var stream = File.OpenRead(file);
        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt16() != 0x5A4D) throw new InvalidDataException("Not a PE file (no MZ header).");
        stream.Position = 0x3C;
        var peOffset = reader.ReadInt32();
        stream.Position = peOffset;
        if (reader.ReadUInt32() != 0x00004550) throw new InvalidDataException("Not a PE file (no PE signature).");
        reader.ReadUInt16(); // machine
        var count = reader.ReadUInt16();
        stream.Position += 12;
        var optionalHeaderSize = reader.ReadUInt16();
        reader.ReadUInt16(); // characteristics
        stream.Position += optionalHeaderSize;

        var sections = new List<Section>();
        for (var i = 0; i < count; i++)
        {
            var name = Encoding.ASCII.GetString(reader.ReadBytes(8)).TrimEnd('\0');
            var virtualSize = reader.ReadUInt32();
            var virtualAddress = reader.ReadUInt32();
            var rawSize = reader.ReadUInt32();
            var rawPointer = reader.ReadUInt32();
            stream.Position += 16;
            sections.Add(new Section(name, virtualAddress, virtualSize, rawPointer, rawSize));
        }
        return sections;
    }

    /// <summary>
    /// Confirms that every section except resources (and relocations, which Windows may move) is byte-identical
    /// and at the same address in both files: i.e. only resources changed.
    /// </summary>
    public static void VerifyOnlyResourcesChanged(string original, string modified)
    {
        var before = ReadSections(original);
        var after = ReadSections(modified);
        using var a = File.OpenRead(original);
        using var b = File.OpenRead(modified);
        foreach (var s in before.Where(s => s.Name != ".rsrc"))
        {
            var match = after.FirstOrDefault(x => x.Name == s.Name)
                ?? throw new InvalidDataException($"Section {s.Name} disappeared.");
            if (s.Name != ".reloc" && match.VirtualAddress != s.VirtualAddress)
                throw new InvalidDataException($"Section {s.Name} moved.");
            if (match.RawSize != s.RawSize || !SameBytes(a, s.RawPointer, b, match.RawPointer, s.RawSize))
                throw new InvalidDataException($"Section {s.Name} changed.");
        }
    }

    static bool SameBytes(Stream a, long aOffset, Stream b, long bOffset, long length)
    {
        var bufA = new byte[1 << 20];
        var bufB = new byte[1 << 20];
        a.Position = aOffset;
        b.Position = bOffset;
        while (length > 0)
        {
            var n = (int)Math.Min(bufA.Length, length);
            a.ReadExactly(bufA, 0, n);
            b.ReadExactly(bufB, 0, n);
            if (!bufA.AsSpan(0, n).SequenceEqual(bufB.AsSpan(0, n))) return false;
            length -= n;
        }
        return true;
    }

    static string Id(IntPtr p) => (p.ToInt64() >> 16) == 0 ? "#" + p.ToInt64() : Marshal.PtrToStringUni(p)!;

    const uint DONT_RESOLVE_DLL_REFERENCES = 0x1, LOAD_LIBRARY_AS_DATAFILE = 0x2, LOAD_LIBRARY_AS_IMAGE_RESOURCE = 0x20;

    delegate bool EnumNamesProc(IntPtr module, IntPtr type, IntPtr name, IntPtr param);
    delegate bool EnumLangsProc(IntPtr module, IntPtr type, IntPtr name, ushort language, IntPtr param);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
    [DllImport("kernel32")] static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool EnumResourceNames(IntPtr module, IntPtr type, EnumNamesProc callback, IntPtr param);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool EnumResourceLanguages(IntPtr module, IntPtr type, IntPtr name, EnumLangsProc callback, IntPtr param);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr FindResourceEx(IntPtr module, IntPtr type, IntPtr name, ushort language);
    [DllImport("kernel32")] static extern uint SizeofResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32")] static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32")] static extern IntPtr LockResource(IntPtr data);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr BeginUpdateResource(string file, bool deleteExisting);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool UpdateResource(IntPtr update, IntPtr type, IntPtr name, ushort language, byte[] data, uint size);
    [DllImport("kernel32", SetLastError = true)] static extern bool EndUpdateResource(IntPtr update, bool discard);
}
