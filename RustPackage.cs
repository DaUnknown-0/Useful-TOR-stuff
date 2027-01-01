// The mods in Rust - Copyright (C) 2026-2027 DaUnknown-0. Licensed under GPL-3.0-or-later.
// The package with the Rust versions: check it, put it in, take it back. The patcher (TorRustSwitch) has the same file.
//
// BepInEx/rust/package    the Rust version: manifest.txt and the files, laid out as in BepInEx/plugins
// BepInEx/rust/original   the C# DLLs while the Rust version runs
// BepInEx/rust/state.txt  want    "rust": use it from the next start on (set by RustMove)
//                         active  "rust": the files in plugins are the Rust version, "switching": broken off in the middle
//                         start   "begun" until the main menu stands, then "ok"
//                         failed  why the original came back
//                         gaveup  the version that did not start: not tried again by itself
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace TorRust
{
    internal sealed class RustState
    {
        private readonly string file;
        private readonly SortedDictionary<string, string> values = new();

        public RustState(string bepInEx)
        {
            file = Path.Combine(bepInEx, "rust", "state.txt");
            if (!File.Exists(file)) return;
            foreach (string line in File.ReadAllLines(file))
                if (line.IndexOf('=') is var i and > 0) values[line[..i]] = line[(i + 1)..];
        }
        public string this[string key]
        {
            get => values.TryGetValue(key, out var v) ? v : "";
            set { if (string.IsNullOrEmpty(value)) values.Remove(key); else values[key] = value.Replace('\r', ' ').Replace('\n', ' '); }
        }
        public bool Wanted => this["want"] == "rust";
        public bool Active => this["active"] == "rust";
        /// <summary>Never half a file: written beside the old one, then put in its place.</summary>
        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllLines(file + ".new", values.Select(v => v.Key + "=" + v.Value));
            File.Move(file + ".new", file, true);
        }
    }

    /// <summary>What manifest.txt says. One entry per line, parts separated by "|":
    /// "version|1.10.0.1", "bits|32", "mod|guid|name|Rust version|C# version|assembly|file,file", "file|sha256|size|path",
    /// "patcher|sha256|size|TorRustSwitch.dll". Files that belong to no mod are needed by all of them.
    /// Every mod is updated by itself (mods/ff/manager/src/rust_update.rs), "host|2" says which package brought the host and this switch.</summary>
    internal sealed class RustPackage
    {
        internal sealed record Mod(string Guid, string Name, string Version, string Basis, string Assembly, string[] Files);
        internal sealed record Item(string Hash, long Size, string Path);
        public string Folder { get; private init; } = "";
        public string Version { get; private set; } = "";
        public string Host { get; private set; } = "";
        public int Bits { get; private set; }
        public List<Mod> Mods { get; } = new();
        public List<Item> Files { get; } = new();
        /// <summary>The DLL for BepInEx/patchers that changes over at the start of the game.</summary>
        public Item Patcher { get; private set; }

        public static string FolderIn(string bepInEx) => Path.Combine(bepInEx, "rust", "package");

        /// <summary>Null when there is none or it cannot be read.</summary>
        public static RustPackage Read(string bepInEx) => ReadFrom(FolderIn(bepInEx));
        public static RustPackage ReadFrom(string folder)
        {
            try
            {
                var p = new RustPackage { Folder = folder };
                string manifest = Path.Combine(p.Folder, "manifest.txt");
                if (!File.Exists(manifest)) return null;
                foreach (string line in File.ReadAllLines(manifest))
                {
                    string[] f = line.Split('|');
                    switch (f[0])
                    {
                        case "version": p.Version = f[1]; break;
                        case "host": p.Host = f[1].Trim(); break;
                        case "bits": p.Bits = int.Parse(f[1]); break;
                        case "mod": p.Mods.Add(new Mod(f[1], f[2], f[3], f[4], f[5], f[6].Split(',').Select(Inside).ToArray())); break;
                        case "file": p.Files.Add(new Item(f[1], long.Parse(f[2]), Inside(f[3]))); break;
                        case "patcher": p.Patcher = new Item(f[1], long.Parse(f[2]), Inside(f[3])); break;
                    }
                }
                return p.Version != "" && p.Patcher != null && p.Mods.Count > 0 && p.Mods.All(m => m.Files.All(n => p.Files.Any(i => i.Path == n))) ? p : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException or OverflowException or InvalidDataException) { return null; }
        }
        // A manifest may come from a download: no path in it leads out of the folder.
        private static string Inside(string path)
        {
            path = path.Replace('\\', '/');
            if (path == "" || path.StartsWith('/') || path.Contains(':') || path.Split('/').Any(p => p is "" or "." or "..")) throw new InvalidDataException(path);
            return path;
        }

        /// <summary>Runs in this process? The Rust version is built for 32 bits, the game from Epic and the Microsoft Store has 64.</summary>
        public bool Fits => Bits == IntPtr.Size * 8;

        /// <summary>The first file that is missing or damaged, null when all are whole.</summary>
        public string Damaged()
        {
            foreach (var f in Files.Append(Patcher))
            {
                string path = Path.Combine(Folder, f.Path);
                if (!File.Exists(path) || new FileInfo(path).Length != f.Size) return f.Path;
                using var stream = File.OpenRead(path);
                using var sha = SHA256.Create();
                if (!Convert.ToHexString(sha.ComputeHash(stream)).Equals(f.Hash, StringComparison.OrdinalIgnoreCase)) return f.Path;
            }
            return null;
        }
        /// <summary>The files for these mods, with the ones that all need.</summary>
        public List<Item> FilesFor(ICollection<Mod> mods) => mods.Count == 0 ? new List<Item>()
            : Files.Where(f => mods.Any(m => m.Files.Contains(f.Path)) || !Mods.Any(m => m.Files.Contains(f.Path))).ToList();
    }
}
