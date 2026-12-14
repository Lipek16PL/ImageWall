using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AdminToys;
using CommandSystem;
using LabApi.Events.Handlers;
using LabApi.Features;
using LabApi.Features.Console;
using LabApi.Features.Wrappers;
using LabApi.Loader.Features.Paths;
using LabApi.Loader.Features.Plugins;
using UnityEngine;
using PrimitiveObjectToy = LabApi.Features.Wrappers.PrimitiveObjectToy;
using Logger = LabApi.Features.Console.Logger;

namespace ImageWall
{
    /// <summary>Config (YAML) - limity wydajności i uprawnienia.</summary>
    public class Config
    {
        public bool IsEnabled { get; set; } = true;

        /// <summary>Jeśli lista jest pusta: komendy mają wszyscy z dostępem do Remote Admin. Jeśli nie: tylko te UserId (np. 7656...@steam).</summary>
        public List<string> AllowedUserIds { get; set; } = new List<string>();

        public int MaxWidthStatic { get; set; } = 128;
        public int MaxWidthAnimated { get; set; } = 48;
        public int MaxFrames { get; set; } = 120;
        public float MinFrameDelay { get; set; } = 0.05f;

        /// <summary>Limit obiektów jednego obrazu statycznego. Powyżej plugin sam obniża dokładność kolorów, a potem rozdzielczość.</summary>
        public int MaxObjectsStatic { get; set; } = 6000;
        /// <summary>Limit ruchomych obiektów jednej animacji (nieruchome tło jest sklejane i nie liczy się).</summary>
        public int MaxObjectsAnimated { get; set; } = 1500;
        /// <summary>Ostrzeżenie, gdy suma obiektów wszystkich obrazów przekroczy tę wartość.</summary>
        public int TotalObjectBudget { get; set; } = 25000;

        /// <summary>Tolerancja sklejania kolorów w obrazach statycznych (0-255). 6 = niewidoczna dla oka, a sklejania jest dużo.</summary>
        public int DefaultTol { get; set; } = 6;
        /// <summary>Krok zaokrąglania kolorów w GIF-ach (1 = pełne kolory). Obrazy statyczne domyślnie mają pełne kolory.</summary>
        public int DefaultQuantAnimated { get; set; } = 4;
        /// <summary>Próg ignorowania drobnych zmian koloru między klatkami GIF-a (mniej danych do wysłania).</summary>
        public int AnimThreshold { get; set; } = 8;

        /// <summary>Ile obiektów tworzymy na klatkę gry (mniej = łagodniej dla sieci).</summary>
        public int SpawnPerFrame { get; set; } = 60;
        /// <summary>Ile pikseli animacji aktualizujemy na klatkę gry.</summary>
        public int ChangesPerFrame { get; set; } = 150;
        /// <summary>Limit zmian pikseli na sekundę. Gdy GIF zmienia ich więcej, jest spowalniany zamiast zalewać sieć (wywalanie graczy).</summary>
        public int MaxChangesPerSecond { get; set; } = 3000;
        public float GrabInterval { get; set; } = 0.15f;
    }

    public class ImageWallPlugin : Plugin<Config>
    {
        public override string Name => "ImageWall";
        public override string Description => "Place images and GIFs as object-based pixels and persist their placements between rounds.";
        public override string Author => "Lipek16PL";
        public override Version Version => new Version(4, 1, 2);
        public override Version RequiredApiVersion => new Version(2, 0, 0);

        public static ImageWallPlugin Instance;

        public string Root => Path.Combine(PathManager.Configs.FullName, "ImageWall");
        public string ImagesDir => Path.Combine(Root, "images");
        public string SavePath => Path.Combine(Root, "placements.json");

        public override void Enable()
        {
            Instance = this;
            Directory.CreateDirectory(ImagesDir);
            ServerEvents.RoundStarted += OnRoundStarted;
            ServerEvents.RoundRestarted += OnRoundRestarted;
            PlayerEvents.Left += OnPlayerLeft;
            Logger.Info($"[ImageWall] Enabled. Author: {Author}. Placements file: {SavePath}");
            if (Room.List.Any())
                ImageManager.OnRoundStarted();
        }

        public override void Disable()
        {
            ServerEvents.RoundStarted -= OnRoundStarted;
            ServerEvents.RoundRestarted -= OnRoundRestarted;
            PlayerEvents.Left -= OnPlayerLeft;
            ImageManager.Shutdown();
            Instance = null;
        }

        private void OnRoundStarted() => ImageManager.OnRoundStarted();
        private void OnRoundRestarted() => ImageManager.ForgetAll();
        private void OnPlayerLeft(LabApi.Events.Arguments.PlayerEvents.PlayerLeftEventArgs ev) => ImageManager.OnPlayerLeft(ev.Player);
    }

    /// <summary>
    /// Własny "silnik" korutyn. Zwykłe korutyny Unity nie giną, gdy inny plugin wywoła Timing.KillCoroutines()
    /// (MEC), przez co animacje przestawały działać po jakimś czasie.
    /// </summary>
    public sealed class ImageWallRunner : MonoBehaviour { }

    // ------------------------------------------------------------------ dane

    [Serializable]
    public class ImageEntry
    {
        public string Name;        // nazwa wpisu (domyślnie = nazwa pliku)
        public string File;        // plik .png/.jpg/.gif w images/ ALBO folder z klatkami PNG/JPG
        public string Room;        // RoomName jako tekst
        public string Zone;        // strefa pokoju (LightContainment, HeavyContainment, Entrance, Surface)
        public int Index;          // który z kilku pokoi o tej samej nazwie i strefie (0 = pierwszy)
        public bool Absolute;      // true = pozycja bezwzględna na mapie
        public bool AbsForced;     // Absolute wymuszone przez abs=1 (działa tylko przy takiej samej mapie w każdej rundzie)
        public Vector3 LocalPos;   // środek obrazu: względem pokoju (albo światowa, gdy Absolute)
        public Vector3 LocalEuler; // rotacja: względem pokoju (albo światowa, gdy Absolute)
        public int Width = 32;     // szerokość w pikselach (wysokość z proporcji)
        public float PixelSize = 0.08f;
        public float Fps = 0f;     // 0 = z pliku GIF (dla folderu klatek: 8)
        public int Quant = 0;      // krok zaokrąglania kolorów: 0 = domyślnie, 1 = pełne kolory
        public int Tol = 0;        // tolerancja sklejania (obrazy statyczne): 0 = domyślnie, <0 = dokładnie, >0 = wartość
        public int Dither = 0;     // 1 = dithering
        public float Sharpen = 0f; // 0 = domyślnie (0.25), <0 = wyłączone, >0 = siła
        public float Bright = 0f;  // 0 = bez zmian (1.0)
        public float Contrast = 0f;// 0 = bez zmian (1.0)
        public bool TwoSided;      // widoczny z obu stron
        public bool Hidden;        // ukryty (zapisany, ale niewidoczny)
    }

    [Serializable]
    public class Store { public List<ImageEntry> Entries = new List<ImageEntry>(); }

    // ------------------------------------------------------------------ manager

    public static class ImageManager
    {
        private static Config Cfg => ImageWallPlugin.Instance?.Config ?? new Config();
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            IncludeFields = true,
            IgnoreReadOnlyProperties = true,
            WriteIndented = true
        };

        private static readonly int[] Bayer = { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };

        /// <summary>Prostokąt jednolitego koloru (po sklejeniu pikseli).</summary>
        private struct Cell
        {
            public int X, Y, W, H;
            public Color32 C;
            public int Pix;     // indeks piksela (tylko ruchome piksele animacji), inaczej -1
        }

        private sealed class Part
        {
            public PrimitiveObjectToy Toy;
            public float Ox, Oy, Oz;   // przesunięcie środka części od środka obrazu (m)
            public bool Dynamic;       // zmienia kolor w animacji
        }

        private sealed class Live
        {
            public ImageEntry Entry;
            public List<Color32[]> Frames;
            public List<float> Delays;
            public int W, H;
            public float PS;                   // rozmiar piksela po ewentualnym ograniczeniu szerokości
            public Vector3 Origin;
            public Quaternion Rot;
            public List<Cell> Plan;
            public int DynCount;
            public List<int[]> Changes;        // animacja: które piksele zmieniają się przy przejściu z klatki f na f+1
            public List<Part> Parts = new List<Part>();
            public Part[] PixelParts;          // animacja: część dla piksela o danym indeksie
            public bool Ready, Cancelled;
            public bool Animated => Frames.Count > 1;
            public Coroutine Build, Anim;
        }

        private sealed class Cached
        {
            public List<Color32[]> Frames;
            public List<float> Delays;
            public int W, H;
        }

        private static readonly Dictionary<string, Live> Active = new Dictionary<string, Live>();
        private static readonly Dictionary<string, Cached> Cache = new Dictionary<string, Cached>();
        private static readonly Dictionary<string, int> Retries = new Dictionary<string, int>();
        private static Coroutine _spawnAll;
        private static string _lastReport = "(no images have been spawned this round)";
        private static string _lastWhy = "";

        // =================================================================== korutyny

        private static ImageWallRunner _runner;

        private static ImageWallRunner Runner
        {
            get
            {
                if (_runner == null)
                {
                    var go = new GameObject("ImageWallRunner");
                    UnityEngine.Object.DontDestroyOnLoad(go);
                    _runner = go.AddComponent<ImageWallRunner>();
                }
                return _runner;
            }
        }

        private static Coroutine Run(IEnumerator it) => Runner.StartCoroutine(it);

        private static void Stop(Coroutine c)
        {
            if (c != null && _runner != null) _runner.StopCoroutine(c);
        }

        public static void Shutdown()
        {
            DespawnAll();
            if (_runner != null) UnityEngine.Object.Destroy(_runner.gameObject);
            _runner = null;
        }

        // =================================================================== zapis / odczyt (odporny na uszkodzenia)

        private static Store TryLoad(string path)
        {
            if (!File.Exists(path)) return null;
            try
            {
                var store = JsonSerializer.Deserialize<Store>(File.ReadAllText(path), JsonOptions);
                if (store == null || store.Entries == null)
                {
                    Logger.Error($"[ImageWall] Invalid placements data in {path}.");
                    return null;
                }
                return store;
            }
            catch (Exception e) { Logger.Error($"[ImageWall] Could not read {path}: {e.Message}"); return null; }
        }

        public static Store Load()
        {
            string p = ImageWallPlugin.Instance.SavePath;

            var s = TryLoad(p);
            if (s != null) return s;

            var b = TryLoad(p + ".bak");
            if (b != null)
            {
                Logger.Warn("[ImageWall] placements.json is invalid; loaded the .bak backup instead.");
                return b;
            }

            if (File.Exists(p))
            {
                // Preserve invalid data for manual recovery instead of silently overwriting it.
                try { File.Copy(p, p + ".corrupt", true); } catch { }
                Logger.Error("[ImageWall] placements.json is invalid and no backup is available. The original was preserved as placements.json.corrupt.");
            }
            return new Store();
        }

        public static bool Save(Store s)
        {
            string tmp = null;
            string backupTmp = null;
            try
            {
                string p = ImageWallPlugin.Instance.SavePath;
                if (s == null || s.Entries == null)
                    throw new InvalidDataException("The placements store is empty or invalid.");
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                tmp = p + ".tmp";
                string json = JsonSerializer.Serialize(s, JsonOptions);
                var verified = JsonSerializer.Deserialize<Store>(json, JsonOptions);
                if (verified?.Entries == null || verified.Entries.Count != s.Entries.Count)
                    throw new InvalidDataException("The saved placements did not pass the serialization check.");
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                if (File.Exists(p))
                {
                    string backup = p + ".bak";
                    backupTmp = backup + ".tmp";
                    if (File.Exists(backupTmp)) File.Delete(backupTmp);
                    File.Replace(tmp, p, backupTmp);
                    try
                    {
                        if (File.Exists(backup)) File.Delete(backup);
                        File.Move(backupTmp, backup);
                        backupTmp = null;
                    }
                    catch (Exception backupError)
                    {
                        Logger.Warn($"[ImageWall] Placements were saved, but the backup could not be updated: {backupError.Message}");
                    }
                }
                else
                    File.Move(tmp, p);
                return true;
            }
            catch (Exception e)
            {
                Logger.Error($"[ImageWall] FAILED TO SAVE placements: {e}");
                if (!string.IsNullOrEmpty(tmp) && File.Exists(tmp))
                {
                    try { File.Delete(tmp); }
                    catch (Exception cleanupError) { Logger.Warn($"[ImageWall] Could not remove temporary file {tmp}: {cleanupError.Message}"); }
                }
                if (!string.IsNullOrEmpty(backupTmp) && File.Exists(backupTmp))
                {
                    try { File.Delete(backupTmp); }
                    catch (Exception cleanupError) { Logger.Warn($"[ImageWall] Could not remove temporary file {backupTmp}: {cleanupError.Message}"); }
                }
                return false;
            }
        }

        private const string SaveFailed = "Could not save placements to disk. Check the server log and file permissions; the change was not confirmed.";

        public static IEnumerable<string> ListFiles()
        {
            string dir = ImageWallPlugin.Instance.ImagesDir;
            foreach (var f in Directory.GetFiles(dir).Where(IsImage)) yield return Path.GetFileName(f);
            foreach (var d in Directory.GetDirectories(dir)) yield return Path.GetFileName(d) + "/  (folder klatek)";
        }

        // =================================================================== pokoje i położenie

        private static bool IsUnnamed(Room r) => r.Name.ToString() == "Unnamed";

        private static List<Room> Candidates(string name, string zone) =>
            Room.List.Where(r => r.Name.ToString() == name && (string.IsNullOrEmpty(zone) || r.Zone.ToString() == zone)).ToList();

        private static Room FindRoom(ImageEntry e)
        {
            var c = Candidates(e.Room, e.Zone);
            if (c.Count == 0 && !string.IsNullOrEmpty(e.Zone)) c = Candidates(e.Room, null);
            if (c.Count == 0) return null;
            return c[Mathf.Clamp(e.Index, 0, c.Count - 1)];
        }

        /// <summary>Światowy środek i rotacja obrazu na podstawie zapisu. false = brak pokoju w tej rundzie.</summary>
        private static bool Frame(ImageEntry e, out Vector3 origin, out Quaternion rot)
        {
            if (e.Absolute)
            {
                origin = e.LocalPos;
                rot = Quaternion.Euler(e.LocalEuler);
                return true;
            }

            Room room = FindRoom(e);
            if (room == null) { origin = Vector3.zero; rot = Quaternion.identity; return false; }
            origin = room.Position + room.Rotation * e.LocalPos;
            rot = room.Rotation * Quaternion.Euler(e.LocalEuler);
            return true;
        }

        /// <summary>
        /// Zapisuje światową pozycję/rotację do wpisu. Zwraca null, gdy OK, albo komunikat błędu.
        /// Reguła: powierzchnia (stały układ) = pozycja bezwzględna; pokój z nazwą = względem pokoju;
        /// pokój BEZ nazwy w losowej mapie nie da się zapamiętać (chyba że abs=1).
        /// </summary>
        private static string FillPlacement(ImageEntry e, Vector3 pos, Quaternion rot, Room room, bool forceAbs)
        {
            if (forceAbs) e.AbsForced = true;

            if (room == null)
            {
                if (!e.Absolute && !e.AbsForced) return "No room was found at this position.";
                e.Absolute = true;
                e.LocalPos = pos;
                e.LocalEuler = rot.eulerAngles;
                return null;
            }

            string zone = room.Zone.ToString();
            bool surface = zone == "Surface";

            if (!surface && !e.AbsForced && IsUnnamed(room))
                return "This room has no name. Since the map is randomized, the image would be placed elsewhere next round. " +
                       "Use a named room (check 'img room'), or add abs=1 if your map uses the same fixed seed every round.";

            e.Room = room.Name.ToString();
            e.Zone = zone;
            e.Index = Mathf.Max(0, Candidates(e.Room, e.Zone).IndexOf(room));
            e.Absolute = surface || e.AbsForced;   // powierzchnia ma stały układ, reszta mapy jest losowa

            if (e.Absolute)
            {
                e.LocalPos = pos;
                e.LocalEuler = rot.eulerAngles;
            }
            else
            {
                e.LocalPos = Quaternion.Inverse(room.Rotation) * (pos - room.Position);
                e.LocalEuler = (Quaternion.Inverse(room.Rotation) * rot).eulerAngles;
            }
            return null;
        }

        private static Vector3 FlatForward(Player p)
        {
            Vector3 d = p.Camera.forward; d.y = 0f;
            if (d.sqrMagnitude < 0.01f) d = Vector3.forward;
            return d.normalized;
        }

        public static string RoomInfo(Player p)
        {
            Room r = Room.GetRoomAtPosition(p.Position);
            if (r == null) return "You are not standing in a room.";

            string name = r.Name.ToString(), zone = r.Zone.ToString();
            int same = Candidates(name, zone).Count;
            string verdict;
            if (zone == "Surface") verdict = "SURFACE - fixed layout; the image is saved at an absolute position.";
            else if (IsUnnamed(r)) verdict = "UNNAMED - randomized maps cannot reliably restore this position. Use a named room or abs=1 with a fixed seed.";
            else if (same == 1) verdict = "Named room, appears once - the image will return here.";
            else verdict = $"Named room, but {same} instances exist - the image may return to a different instance.";
            return $"Room: {name}   Zone: {zone}\n{verdict}";
        }

        // =================================================================== opisy / diagnostyka

        public static string Describe(ImageEntry x)
        {
            string state;
            if (x.Hidden) state = "hidden";
            else if (Active.TryGetValue(x.Name, out var l) && l.Plan != null) state = $"objects: {l.Plan.Count}";
            else if (!Frame(x, out _, out _)) state = "ROOM MISSING this round";
            else state = "not spawned";
            string mode = x.Absolute ? (x.AbsForced ? " [abs]" : " [surface]") : "";
            return $"{x.Name}  [{x.File}] -> {x.Room}{mode} ({x.Width}px, {state})";
        }

        public static string Info(string name)
        {
            var e = Load().Entries.FirstOrDefault(x => x.Name == name);
            if (e == null) return "No such entry.";

            var sb = new StringBuilder();
            sb.AppendLine($"Name: {e.Name}   File: {e.File}");
            sb.AppendLine($"Room: {e.Room}   Zone: {(string.IsNullOrEmpty(e.Zone) ? "?" : e.Zone)}   Instance: {e.Index}   Mode: {(e.Absolute ? (e.AbsForced ? "absolute (abs=1)" : "absolute (surface)") : "room-relative")}");
            sb.AppendLine($"Width: {e.Width}px   Pixel: {e.PixelSize:0.###} m   FPS: {(e.Fps > 0 ? e.Fps.ToString("0.#") : "auto")}");
            sb.AppendLine($"q: {(e.Quant > 0 ? e.Quant.ToString() : "default")}   tol: {(e.Tol == 0 ? "default" : e.Tol < 0 ? "0 (exact)" : e.Tol.ToString())}   dither: {e.Dither}   sharp: {(e.Sharpen == 0 ? "0.25 (default)" : e.Sharpen < 0 ? "off" : e.Sharpen.ToString("0.##"))}   b: {(e.Bright > 0 ? e.Bright : 1f):0.##}   c: {(e.Contrast > 0 ? e.Contrast : 1f):0.##}");
            sb.AppendLine($"Two-sided: {(e.TwoSided ? "yes" : "no")}   Hidden: {(e.Hidden ? "yes" : "no")}");
            if (Active.TryGetValue(e.Name, out var l))
                sb.AppendLine($"On map: {l.W}x{l.H}px, {l.Plan.Count} objects{(l.Animated ? $" ({l.DynCount} moving, {l.Frames.Count} frames)" : "")}, size {l.W * l.PS:0.##} x {l.H * l.PS:0.##} m");
            else
                sb.AppendLine(Frame(e, out _, out _) ? "On map: not present (hidden or not spawned yet)." : "On map: not present - ROOM MISSING this round.");
            return sb.ToString().TrimEnd();
        }

        public static string Status()
        {
            string p = ImageWallPlugin.Instance.SavePath;
            var store = Load();
            int rooms = Room.List.Count();
            int unnamed = Room.List.Count(IsUnnamed);

            var sb = new StringBuilder();
            sb.AppendLine($"Placements file: {p}");
            sb.AppendLine($"  exists: {(File.Exists(p) ? "yes" : "NO")}   .bak backup: {(File.Exists(p + ".bak") ? "yes" : "no")}   saved entries: {store.Entries.Count}");
            sb.AppendLine($"Images folder: {ImageWallPlugin.Instance.ImagesDir}");
            sb.AppendLine($"Rooms on map: {rooms} (unnamed: {unnamed})");
            sb.AppendLine($"Images on map: {Active.Count}   total objects: {TotalObjects()} (recommended max {Cfg.TotalObjectBudget})");
            sb.AppendLine("Last spawn: " + _lastReport);
            return sb.ToString().TrimEnd();
        }

        private static int TotalObjects() => Active.Values.Sum(l => l.Plan?.Count ?? 0);

        // =================================================================== spawn zapisanych

        public static void OnRoundStarted()
        {
            ForgetAll();          // wszystko z poprzedniej rundy jest już zniszczone przez grę - czyścimy nasze odniesienia
            Retries.Clear();
            SpawnAllSaved();
        }

        public static void SpawnAllSaved()
        {
            Stop(_spawnAll);
            _spawnAll = Run(SpawnSavedRoutine());
        }

        private static IEnumerator SpawnSavedRoutine()
        {
            // czekamy, aż mapa się wygeneruje (pokoje istnieją i ich liczba przestała rosnąć)
            float waited = 0f;
            int last = -1, stable = 0;
            while (waited < 25f)
            {
                int count = Room.List.Count();
                if (count > 0 && count == last) { if (++stable >= 3) break; }
                else stable = 0;
                last = count;
                yield return new WaitForSecondsRealtime(0.5f);
                waited += 0.5f;
            }

            var failed = new List<string>();
            int ok = 0, hidden = 0;
            var entries = Load().Entries.ToList();
            foreach (var e in entries)
            {
                if (e.Hidden) { hidden++; continue; }
                if (Active.ContainsKey(e.Name)) continue;

                var live = PrepareFit(e, out _);
                if (live != null) { StartBuild(live); ok++; }
                else failed.Add($"{e.Name} ({_lastWhy})");
                yield return new WaitForSecondsRealtime(0.25f);
            }

            _lastReport = $"saved {entries.Count}, spawned {ok}, hidden {hidden}, failed {failed.Count}" +
                          (failed.Count > 0 ? ": " + string.Join("; ", failed) : "");
            Logger.Info($"[ImageWall] {_lastReport}");
            if (TotalObjects() > Cfg.TotalObjectBudget)
                Logger.Warn($"[ImageWall] {TotalObjects()} total objects (recommended max {Cfg.TotalObjectBudget}); lag may occur.");
        }

        public static void ReloadAll()
        {
            DespawnAll();
            Cache.Clear();
            Retries.Clear();
            SpawnAllSaved();
        }

        // =================================================================== ustawianie / modyfikacja

        public static string Place(Player p, string file, int width, float pixelSize, float fps, bool here, Dictionary<string, string> opts)
        {
            Vector3 worldPos;
            Quaternion worldRot;
            Room room;

            if (here)
            {
                Vector3 dir = FlatForward(p);
                worldPos = p.Camera.position + dir * 2.5f;
                worldRot = Quaternion.LookRotation(dir, Vector3.up);
                room = Room.GetRoomAtPosition(p.Position);
            }
            else
            {
                if (!Physics.Raycast(p.Camera.position, p.Camera.forward, out var hit, 15f))
                    return "Aim at a wall or floor (max 15 m), or use: img here <file>.";

                worldPos = hit.point + hit.normal * 0.02f;
                // podłoga i sufit: górna krawędź obrazu wskazuje w stronę, w którą patrzysz
                Vector3 upHint = Mathf.Abs(hit.normal.y) > 0.9f ? FlatForward(p) : Vector3.up;
                worldRot = Quaternion.LookRotation(-hit.normal, upHint);
                room = Room.GetRoomAtPosition(hit.point);
            }

            if (room == null) return "No room was found at this position.";

            var entry = new ImageEntry
            {
                File = file,
                Width = Mathf.Clamp(width, 4, Cfg.MaxWidthStatic),
                PixelSize = pixelSize,
                Fps = fps
            };
            entry.Name = opts.TryGetValue("nazwa", out var nm) && !string.IsNullOrWhiteSpace(nm) ? nm : file;
            ApplyOpts(entry, opts);

            bool forceAbs = opts.TryGetValue("abs", out var ab) && ab == "1";
            string err = FillPlacement(entry, worldPos, worldRot, room, forceAbs);
            if (err != null) return err;

            var live = PrepareFit(entry, out string note);
            if (live == null) return $"Could not load the image ({_lastWhy}). Use 'img files' to check the file name.";

            var store = Load();
            store.Entries.RemoveAll(x => x.Name == entry.Name);
            store.Entries.Add(entry);
            if (!Save(store)) return SaveFailed;
            Despawn(entry.Name);
            StartBuild(live);

            var sb = new StringBuilder();
            sb.Append($"SAVED '{entry.Name}' in room {entry.Room}. ");
            if (entry.Zone == "Surface") sb.Append("The surface has a fixed layout, so the image will return here. ");
            else if (entry.AbsForced) sb.Append("Absolute position (abs=1): this only works if the map is identical every round. ");
            else if (Candidates(entry.Room, entry.Zone).Count > 1)
                sb.Append($"Warning: multiple rooms match and the map is randomized; the image may return to a different one. ");
            else sb.Append("This room appears once per map, so the image will return here. ");
            sb.Append($"Objects: {live.Plan.Count} (pixels: {live.W * live.H}).");
            if (!string.IsNullOrEmpty(note)) sb.Append(" ").Append(note);
            if (TotalObjects() > Cfg.TotalObjectBudget)
                sb.Append($" WARNING: {TotalObjects()} total objects on the map; lag may occur.");
            return sb.ToString();
        }

        /// <summary>Changes a saved entry, persists it, and refreshes the map image.</summary>
        public static string Modify(string name, Func<ImageEntry, string> change)
        {
            var store = Load();
            var e = store.Entries.FirstOrDefault(x => x.Name == name);
            if (e == null) return "No such entry (see 'img list').";

            string err = change(e);
            if (err != null) return err;

            string note = "";
            Live live = null;
            if (!e.Hidden)
            {
                live = PrepareFit(e, out note);
            }
            if (!Save(store)) return SaveFailed;
            Despawn(name);
            if (live != null) StartBuild(live);
            else if (!e.Hidden) note = $"Could not create image ({_lastWhy}).";
            return ("Saved and refreshed. " + note).Trim();
        }

        public static string ReframeEntry(ImageEntry e, Vector3 pos, Quaternion rot) =>
            FillPlacement(e, pos, rot, e.Absolute ? null : FindRoom(e), false);

        public static bool GetFrame(ImageEntry e, out Vector3 o, out Quaternion r) => Frame(e, out o, out r);

        public static void ApplyOpts(ImageEntry e, Dictionary<string, string> o)
        {
            if (o.TryGetValue("q", out var q) && int.TryParse(q, out var qi)) e.Quant = Mathf.Clamp(qi, 0, 64);
            if (o.TryGetValue("tol", out var tl) && int.TryParse(tl, out var ti2)) e.Tol = ti2 == 0 ? -1 : Mathf.Clamp(ti2, 1, 64);
            if (o.TryGetValue("dither", out var d) && int.TryParse(d, out var di)) e.Dither = di > 0 ? 1 : 0;
            if (o.TryGetValue("sharp", out var s) && TryF(s, out var sf)) e.Sharpen = sf == 0f ? -1f : Mathf.Clamp(sf, 0f, 2f);
            if (o.TryGetValue("b", out var b) && TryF(b, out var bf)) e.Bright = bf <= 0f ? 0f : Mathf.Clamp(bf, 0.3f, 3f);
            if (o.TryGetValue("c", out var c) && TryF(c, out var cf)) e.Contrast = cf <= 0f ? 0f : Mathf.Clamp(cf, 0.3f, 3f);
            if ((o.TryGetValue("dwustronny", out var t) || o.TryGetValue("two-sided", out t)) && int.TryParse(t, out var ti))
                e.TwoSided = ti > 0;
        }

        private static bool TryF(string s, out float v) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);

        public static string Remove(string name)
        {
            var store = Load();
            bool removed = store.Entries.RemoveAll(x => x.Name == name) > 0;
            if (!removed) return "No such entry.";
            if (!Save(store)) return SaveFailed;
            Despawn(name);
            return "Removed.";
        }

        public static void ForgetAll()   // Game objects are destroyed when the round ends.
        {
            Stop(_spawnAll);
            foreach (var g in Grabs.Values) Stop(g.Handle);
            Grabs.Clear();
            foreach (var l in Active.Values) { l.Cancelled = true; Stop(l.Build); Stop(l.Anim); }
            Active.Clear();
        }

        public static void DespawnAll()
        {
            Stop(_spawnAll);
            foreach (var n in Active.Keys.ToList()) Despawn(n);
        }

        // =================================================================== grab / drop

        private sealed class Grab
        {
            public Player Player;
            public Live Live;
            public float Dist;
            public Coroutine Handle;
            public Vector3 Pos;
            public Quaternion Rot;
        }

        private static readonly Dictionary<Player, Grab> Grabs = new Dictionary<Player, Grab>();

        public static string StartGrab(Player p, string name, float dist)
        {
            if (!Active.TryGetValue(name, out var live))
                return "This image is not on the map (see 'img list'). Images spawn after the round starts.";
            if (!live.Ready) return "The image is still spawning; please wait.";
            if (Grabs.ContainsKey(p)) return "You are already holding an image. Use: img drop";
            if (Grabs.Values.Any(x => x.Live == live)) return "Someone else is already holding this image.";

            foreach (var part in live.Parts) if (part.Toy != null) part.Toy.IsStatic = false;

            var g = new Grab { Player = p, Live = live, Dist = Mathf.Clamp(dist, 1f, 10f) };
            ComputeGrabPose(g);
            g.Handle = Run(GrabLoop(g));
            Grabs[p] = g;
            return $"Holding '{name}' ({g.Dist:0.#} m in front of you). Move it, then use 'img drop' to save its position.";
        }

        public static string Drop(Player p)
        {
            if (!Grabs.TryGetValue(p, out var g)) return "You are not holding an image (img grab <name>).";

            Stop(g.Handle);
            Grabs.Remove(p);
            Vector3 oldOrigin = g.Live.Origin;
            Quaternion oldRot = g.Live.Rot;
            ComputeGrabPose(g);
            MoveParts(g.Live, g.Pos, g.Rot);
            RestoreStatic(g.Live);

            Room room = Room.GetRoomAtPosition(g.Pos) ?? Room.GetRoomAtPosition(p.Position);
            var e = g.Live.Entry;
            string oldRoom = e.Room;
            string oldZone = e.Zone;
            int oldIndex = e.Index;
            bool oldAbsolute = e.Absolute;
            Vector3 oldLocalPos = e.LocalPos;
            Vector3 oldLocalEuler = e.LocalEuler;
            string err = FillPlacement(e, g.Pos, g.Rot, room, false);
            if (err != null)
            {
                MoveParts(g.Live, oldOrigin, oldRot);
                return "Could not save this position: " + err;
            }

            g.Live.Origin = g.Pos;
            g.Live.Rot = g.Rot;

            var store = Load();
            store.Entries.RemoveAll(x => x.Name == e.Name);
            store.Entries.Add(e);
            if (!Save(store))
            {
                e.Room = oldRoom;
                e.Zone = oldZone;
                e.Index = oldIndex;
                e.Absolute = oldAbsolute;
                e.LocalPos = oldLocalPos;
                e.LocalEuler = oldLocalEuler;
                MoveParts(g.Live, oldOrigin, oldRot);
                g.Live.Origin = oldOrigin;
                g.Live.Rot = oldRot;
                return SaveFailed;
            }
            return $"Dropped '{e.Name}' in room {e.Room}. Position saved.";
        }

        public static void OnPlayerLeft(Player p)
        {
            if (p == null || !Grabs.TryGetValue(p, out var g)) return;
            Stop(g.Handle);
            Grabs.Remove(p);
            RestoreStatic(g.Live);
        }

        private static void RestoreStatic(Live l)
        {
            foreach (var part in l.Parts) if (part.Toy != null && part.Toy.Base != null) part.Toy.IsStatic = !part.Dynamic;
        }

        private static void ComputeGrabPose(Grab g)
        {
            Vector3 dir = FlatForward(g.Player);
            g.Pos = g.Player.Camera.position + dir * g.Dist;
            g.Rot = Quaternion.LookRotation(dir, Vector3.up);
        }

        private static IEnumerator GrabLoop(Grab g)
        {
            while (true)
            {
                if (g.Player == null || g.Player.IsDestroyed) yield break;
                ComputeGrabPose(g);
                MoveParts(g.Live, g.Pos, g.Rot);
                yield return new WaitForSecondsRealtime(Cfg.GrabInterval);
            }
        }

        private static void MoveParts(Live l, Vector3 center, Quaternion rot)
        {
            foreach (var part in l.Parts)
            {
                if (part.Toy == null || part.Toy.Base == null) continue;
                part.Toy.Position = center + rot * new Vector3(part.Ox, part.Oy, part.Oz);
                part.Toy.Rotation = rot;
            }
        }

        // =================================================================== tworzenie / usuwanie

        private static void Despawn(string name)
        {
            if (!Active.TryGetValue(name, out var live)) return;

            foreach (var gp in Grabs.Where(x => x.Value.Live == live).Select(x => x.Key).ToList())
            {
                Stop(Grabs[gp].Handle);
                Grabs.Remove(gp);
            }

            live.Cancelled = true;
            Stop(live.Build);
            Stop(live.Anim);
            foreach (var part in live.Parts) { try { part.Toy?.Destroy(); } catch { } }
            live.Parts.Clear();
            Active.Remove(name);
        }

        /// <summary>
        /// Przygotowuje obraz; jeśli ma za dużo obiektów (lagi), najpierw delikatnie poluzowuje sklejanie kolorów
        /// (prawie niewidoczne), a dopiero potem zmniejsza rozdzielczość (rozmiar w metrach zostaje).
        /// </summary>
        private static Live PrepareFit(ImageEntry e, out string note)
        {
            note = "";
            int origQ = e.Quant, origTol = e.Tol, origW = e.Width;
            float origPS = e.PixelSize;
            bool changed = false;

            for (int attempt = 0; attempt < 24; attempt++)
            {
                var live = Prepare(e);
                if (live == null) return null;

                int count = live.Animated ? live.DynCount : live.Plan.Count;
                int max = live.Animated ? Cfg.MaxObjectsAnimated : Cfg.MaxObjectsStatic;
                if (count <= max)
                {
                    if (changed)
                        note = $"The image exceeded the {max}-object limit, so it was adjusted automatically: width {e.Width}px" +
                               (live.Animated ? $", q={(e.Quant > 0 ? e.Quant : Cfg.DefaultQuantAnimated)}" : $", tol={(e.Tol > 0 ? e.Tol : Cfg.DefaultTol)}") +
                               ". Physical size is unchanged. Increase the limits in config.yml to allow more objects.";
                    return live;
                }

                changed = true;
                if (live.Animated)
                {
                    int cq = e.Quant > 0 ? e.Quant : Cfg.DefaultQuantAnimated;
                    if (cq < 16) { e.Quant = cq * 2; continue; }
                }
                else
                {
                    int ct = e.Tol < 0 ? 0 : (e.Tol > 0 ? e.Tol : Cfg.DefaultTol);
                    if (ct < 28) { e.Tol = ct < 6 ? 6 : ct < 12 ? 12 : ct < 20 ? 20 : 28; continue; }
                }

                // kolory wyczerpane - zmniejszamy rozdzielczość o 15% i zaczynamy od łagodnych ustawień
                int nw = (int)(e.Width * 0.85f);
                if (nw < 8) return live;
                e.PixelSize *= (float)e.Width / nw;
                e.Width = nw;
                e.Quant = origQ;
                e.Tol = origTol;
            }
            return Prepare(e);
        }

        /// <summary>Wczytuje obraz i planuje obiekty (bez tworzenia ich w grze). null = błąd (powód w _lastWhy).</summary>
        private static Live Prepare(ImageEntry e)
        {
            try
            {
                if (!Frame(e, out Vector3 origin, out Quaternion rot))
                {
                    _lastWhy = $"room '{e.Room}' is missing this round";
                    Logger.Warn($"[ImageWall] '{e.Name}': {_lastWhy}");
                    return null;
                }

                var data = LoadFrames(e);
                if (data == null || data.Frames.Count == 0)
                {
                    _lastWhy = $"could not load file '{e.File}'";
                    Logger.Warn($"[ImageWall] '{e.Name}': {_lastWhy}");
                    return null;
                }

                var live = new Live
                {
                    Entry = e,
                    Frames = data.Frames,
                    Delays = data.Delays,
                    W = data.W,
                    H = data.H,
                    PS = e.PixelSize * e.Width / data.W,   // cały obraz zachowuje zadany rozmiar w metrach
                    Rot = rot,
                    Origin = origin
                };

                int tol = e.Tol < 0 ? 0 : (e.Tol == 0 ? Cfg.DefaultTol : e.Tol);
                int n = live.W * live.H;

                if (live.Animated)
                {
                    // drobne zmiany koloru między klatkami ignorujemy (mniej danych, ten sam wygląd)
                    live.Frames = Stabilize(live.Frames, Cfg.AnimThreshold);

                    // piksele, które NIE zmieniają koloru w całej animacji (tło), sklejamy jak obraz statyczny;
                    // osobne obiekty dostają tylko te, które się zmieniają
                    var constant = new bool[n];
                    var baseFrame = new Color32[n];
                    for (int i = 0; i < n; i++)
                    {
                        Color32 c0 = live.Frames[0][i];
                        bool same = true;
                        for (int f = 1; f < live.Frames.Count; f++)
                            if (!Same(live.Frames[f][i], c0)) { same = false; break; }
                        constant[i] = same;
                        baseFrame[i] = same ? c0 : new Color32(0, 0, 0, 0);
                    }

                    live.Plan = Mesh(baseFrame, live.W, live.H, tol);
                    for (int i = 0; i < n; i++)
                    {
                        if (constant[i]) continue;
                        live.Plan.Add(new Cell { X = i % live.W, Y = i / live.W, W = 1, H = 1, C = live.Frames[0][i], Pix = i });
                        live.DynCount++;
                    }

                    live.Changes = new List<int[]>();
                    for (int f = 0; f < live.Frames.Count; f++)
                    {
                        var a = live.Frames[f];
                        var b = live.Frames[(f + 1) % live.Frames.Count];
                        var list = new List<int>();
                        for (int i = 0; i < n; i++)
                            if (!constant[i] && !Same(a[i], b[i])) list.Add(i);
                        live.Changes.Add(list.ToArray());
                    }
                    live.PixelParts = new Part[n];
                }
                else
                {
                    // obraz statyczny: sklejamy sąsiednie, prawie identyczne piksele w większe prostokąty
                    live.Plan = Mesh(live.Frames[0], live.W, live.H, tol);
                }
                return live;
            }
            catch (Exception ex)
            {
                _lastWhy = "błąd: " + ex.Message;
                Logger.Error($"[ImageWall] prepare '{e.Name}': {ex}");
                return null;
            }
        }

        private static void StartBuild(Live live)
        {
            Active[live.Entry.Name] = live;
            live.Build = Run(Build(live));
        }

        private static IEnumerator Build(Live live)
        {
            int created = 0;
            int perFrame = Mathf.Max(10, Cfg.SpawnPerFrame);

            foreach (var c in live.Plan)
            {
                if (live.Cancelled) yield break;

                var part = CreatePart(live, c);
                if (part == null) { OnBroken(live); yield break; }   // błąd już zalogowany
                live.Parts.Add(part);
                if (c.Pix >= 0) live.PixelParts[c.Pix] = part;

                if (++created % perFrame == 0) yield return null;
            }

            if (live.Cancelled) yield break;
            live.Ready = true;
            if (live.Animated) live.Anim = Run(Animate(live));
        }

        // osobna metoda, bo w iteratorze (yield) nie wolno łapać wyjątków try/catch
        private static Part CreatePart(Live live, Cell c)
        {
            try
            {
                float ps = live.PS;
                bool two = live.Entry.TwoSided;
                float cx = c.X + c.W / 2f, cy = c.Y + c.H / 2f;
                float ox = (cx - live.W / 2f) * ps;
                float oy = (live.H / 2f - cy) * ps;
                float oz = two ? 0.005f : 0f;   // cienki sześcian: przednia ściana na płaszczyźnie obrazu
                Vector3 pos = live.Origin + live.Rot * new Vector3(ox, oy, oz);
                Vector3 scale = new Vector3(c.W * ps + 0.0015f, c.H * ps + 0.0015f, two ? 0.01f : 1f);

                // WSZYSTKO ustawiamy PRZED wysłaniem do graczy: jedna wiadomość sieciowa na obiekt zamiast kilku,
                // dzięki czemu kolory nie giną i sieć nie jest zalewana
                var toy = PrimitiveObjectToy.Create(pos, live.Rot, scale, null, false);
                toy.Type = two ? PrimitiveToyType.Cube : PrimitiveToyType.Quad;
                bool dynamic = c.Pix >= 0;
                toy.IsStatic = !dynamic;   // nieruchome = lżejsze dla sieci
                toy.Color = c.C;
                toy.Flags = c.C.a > 0 ? PrimitiveFlags.Visible : PrimitiveFlags.None;   // Visible = bez kolizji
                toy.Spawn();
                return new Part { Toy = toy, Ox = ox, Oy = oy, Oz = oz, Dynamic = dynamic };
            }
            catch (Exception ex)
            {
                Logger.Error($"[ImageWall] build '{live.Entry.Name}': {ex}");
                return null;
            }
        }

        /// <summary>Zmienia kolor jednego piksela animacji. false = obiekt już nie istnieje (np. po zmianie rundy).</summary>
        private static bool TryChange(Live live, int i, Color32[] prev, Color32[] cur)
        {
            try
            {
                var part = live.PixelParts[i];
                if (part == null) return true;
                if (part.Toy == null || part.Toy.Base == null) return false;

                part.Toy.Color = cur[i];
                bool wasVisible = prev[i].a > 0, isVisible = cur[i].a > 0;
                if (wasVisible != isVisible) part.Toy.Flags = isVisible ? PrimitiveFlags.Visible : PrimitiveFlags.None;
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn($"[ImageWall] animation '{live.Entry.Name}': {ex.Message}");
                return false;
            }
        }

        private static IEnumerator Animate(Live live)
        {
            int f = 0;
            int perFrame = Mathf.Max(30, Cfg.ChangesPerFrame);
            float maxCps = Mathf.Max(200f, Cfg.MaxChangesPerSecond);

            while (true)
            {
                if (live.Cancelled) yield break;

                // nikt nie gra = nie ma po co wysyłać zmian
                if (!Player.ReadyList.Any()) { yield return new WaitForSecondsRealtime(1f); continue; }

                var idx = live.Changes[f];
                // im więcej pikseli się zmienia, tym dłużej trwa klatka: GIF zwalnia zamiast zalewać sieć i wywalać graczy
                float wait = Mathf.Max(live.Delays[f], idx.Length / maxCps);
                yield return new WaitForSecondsRealtime(wait);
                if (live.Cancelled) yield break;

                int next = (f + 1) % live.Frames.Count;
                var prev = live.Frames[f];
                var cur = live.Frames[next];

                for (int k = 0; k < idx.Length; k++)
                {
                    if (!TryChange(live, idx[k], prev, cur)) { OnBroken(live); yield break; }
                    if ((k + 1) % perFrame == 0) yield return null;   // rozkładamy na kilka klatek gry
                }
                f = next;
            }
        }

        /// <summary>Obiekty obrazu przestały istnieć albo tworzenie się nie udało: próbujemy odbudować (max 3 razy).</summary>
        private static void OnBroken(Live live)
        {
            if (live.Cancelled) return;
            live.Cancelled = true;
            string name = live.Entry.Name;

            Retries.TryGetValue(name, out int n);
            if (n >= 3)
            {
                Logger.Error($"[ImageWall] '{name}': image failed 3 times; giving up. Use 'img reload'.");
                return;
            }
            Retries[name] = n + 1;
            Logger.Warn($"[ImageWall] '{name}': rebuilding image (attempt {n + 1}/3).");
            Run(RebuildLater(name));
        }

        private static IEnumerator RebuildLater(string name)
        {
            yield return new WaitForSecondsRealtime(1.5f);
            var e = Load().Entries.FirstOrDefault(x => x.Name == name);
            if (e == null || e.Hidden) yield break;

            Despawn(name);
            var live = PrepareFit(e, out _);
            if (live != null) StartBuild(live);
        }

        // =================================================================== sklejanie pikseli (greedy meshing z tolerancją)

        private static bool Same(Color32 a, Color32 b) => a.r == b.r && a.g == b.g && a.b == b.b && a.a == b.a;

        private static bool Near(Color32 a, Color32 b, int tol)
        {
            if (b.a == 0) return false;
            return Math.Abs(a.r - b.r) <= tol && Math.Abs(a.g - b.g) <= tol && Math.Abs(a.b - b.b) <= tol;
        }

        /// <summary>Drobne zmiany koloru względem tego, co jest już wyświetlane, ignorujemy (histereza).</summary>
        private static List<Color32[]> Stabilize(List<Color32[]> src, int thr)
        {
            if (thr <= 0 || src.Count < 2) return src;

            var res = new List<Color32[]>(src.Count) { src[0] };
            for (int f = 1; f < src.Count; f++)
            {
                var prev = res[f - 1];
                var cur = src[f];
                var o = new Color32[cur.Length];
                for (int i = 0; i < cur.Length; i++)
                {
                    Color32 p = prev[i], c = cur[i];
                    bool near = (p.a == 0 || c.a == 0)
                        ? p.a == c.a
                        : Math.Abs(p.r - c.r) <= thr && Math.Abs(p.g - c.g) <= thr && Math.Abs(p.b - c.b) <= thr;
                    o[i] = near ? p : c;
                }
                res.Add(o);
            }
            return res;
        }

        /// <summary>
        /// Skleja sąsiednie piksele, których kolor różni się od pierwszego o najwyżej tol (na kanał), w prostokąt
        /// i nadaje mu średni kolor. tol=0 = tylko identyczne.
        /// </summary>
        private static List<Cell> Mesh(Color32[] px, int w, int h, int tol)
        {
            var used = new bool[w * h];
            var res = new List<Cell>();

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    if (used[i] || px[i].a == 0) continue;
                    Color32 c = px[i];

                    int rw = 1;
                    while (x + rw < w && !used[i + rw] && Near(px[i + rw], c, tol)) rw++;

                    int rh = 1;
                    bool ok = true;
                    while (y + rh < h && ok)
                    {
                        for (int k = 0; k < rw; k++)
                        {
                            int j = (y + rh) * w + x + k;
                            if (used[j] || !Near(px[j], c, tol)) { ok = false; break; }
                        }
                        if (ok) rh++;
                    }

                    long sr = 0, sg = 0, sb = 0;
                    for (int yy = 0; yy < rh; yy++)
                        for (int xx = 0; xx < rw; xx++)
                        {
                            int j = (y + yy) * w + x + xx;
                            used[j] = true;
                            sr += px[j].r; sg += px[j].g; sb += px[j].b;
                        }
                    int cnt = rw * rh;

                    res.Add(new Cell
                    {
                        X = x, Y = y, W = rw, H = rh, Pix = -1,
                        C = new Color32((byte)(sr / cnt), (byte)(sg / cnt), (byte)(sb / cnt), 255)
                    });
                }
            }
            return res;
        }

        // =================================================================== ładowanie obrazów (PNG / JPG / GIF / folder klatek, z cache)

        private static Cached LoadFrames(ImageEntry e)
        {
            string dir = ImageWallPlugin.Instance.ImagesDir;
            string path = Path.Combine(dir, e.File);
            bool isFolder = Directory.Exists(path);

            if (!isFolder && !File.Exists(path))
            {
                string found = new[] { ".png", ".jpg", ".jpeg", ".gif" }.Select(x => path + x).FirstOrDefault(File.Exists);
                if (found == null) return null;
                path = found;
            }

            bool isGif = !isFolder && Path.GetExtension(path).ToLowerInvariant() == ".gif";
            bool maybeAnimated = isFolder || isGif;
            int width = Mathf.Min(e.Width, maybeAnimated ? Cfg.MaxWidthAnimated : Cfg.MaxWidthStatic);
            int quant = e.Quant > 0 ? e.Quant : (maybeAnimated ? Cfg.DefaultQuantAnimated : 1);

            long stamp = isFolder ? Directory.GetLastWriteTimeUtc(path).Ticks : File.GetLastWriteTimeUtc(path).Ticks;
            string key = $"{path}|{width}|{e.Fps}|{quant}|{e.Dither}|{e.Sharpen}|{e.Bright}|{e.Contrast}|{stamp}";
            if (Cache.TryGetValue(key, out var hit)) return hit;

            var res = new Cached { Frames = new List<Color32[]>(), Delays = new List<float>(), W = width, H = 0 };
            float minDelay = Cfg.MinFrameDelay;
            float fixedDelay = Mathf.Max(minDelay, 1f / (e.Fps > 0 ? e.Fps : 8f));

            if (isFolder)
            {
                var files = Directory.GetFiles(path).Where(IsImage).OrderBy(x => x).Take(Cfg.MaxFrames).ToList();
                foreach (var f in files)
                    if (!AddRaster(File.ReadAllBytes(f), res, e, quant, fixedDelay)) return null;
            }
            else if (isGif)
            {
                bool ok = GifDecoder.Decode(File.ReadAllBytes(path), Cfg.MaxFrames, (px, sw, sh, delay) =>
                {
                    if (res.H == 0)
                    {
                        res.W = Mathf.Min(res.W, sw);   // nie powiększamy ponad oryginał
                        res.H = Mathf.Max(1, Mathf.RoundToInt(res.W * (float)sh / sw));
                    }
                    res.Frames.Add(Finish(Resample(px, sw, sh, res.W, res.H), res.W, res.H, e, quant));
                    float d = e.Fps > 0 ? 1f / e.Fps : delay;
                    res.Delays.Add(Mathf.Max(minDelay, d));
                });
                if (!ok) return null;
            }
            else
            {
                if (!AddRaster(File.ReadAllBytes(path), res, e, quant, fixedDelay)) return null;
            }

            if (res.Frames.Count == 0) return null;
            if (Cache.Count > 40) Cache.Clear();
            Cache[key] = res;
            return res;
        }

        private static bool AddRaster(byte[] bytes, Cached res, ImageEntry e, int quant, float delay)
        {
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                if (!tex.LoadImage(bytes)) return false;
                int sw = tex.width, sh = tex.height;
                var raw = tex.GetPixels32();               // od dołu do góry
                var src = new Color32[raw.Length];
                for (int y = 0; y < sh; y++) Array.Copy(raw, (sh - 1 - y) * sw, src, y * sw, sw);   // odwróć na "od góry"

                if (res.H == 0)
                {
                    res.W = Mathf.Min(res.W, sw);   // nie powiększamy ponad oryginał
                    res.H = Mathf.Max(1, Mathf.RoundToInt(res.W * (float)sh / sw));
                }
                res.Frames.Add(Finish(Resample(src, sw, sh, res.W, res.H), res.W, res.H, e, quant));
                res.Delays.Add(delay);
                return true;
            }
            finally { UnityEngine.Object.Destroy(tex); }
        }

        /// <summary>Downsample by averaging, accounting for transparency.</summary>
        private static Color32[] Resample(Color32[] src, int sw, int sh, int w, int h)
        {
            var dst = new Color32[w * h];
            for (int y = 0; y < h; y++)
            {
                int y0 = y * sh / h;
                int y1 = Math.Min(sh, Math.Max(y0 + 1, (y + 1) * sh / h));
                for (int x = 0; x < w; x++)
                {
                    int x0 = x * sw / w;
                    int x1 = Math.Min(sw, Math.Max(x0 + 1, (x + 1) * sw / w));

                    long r = 0, g = 0, b = 0, a = 0; int n = 0;
                    for (int yy = y0; yy < y1; yy++)
                        for (int xx = x0; xx < x1; xx++)
                        {
                            Color32 c = src[yy * sw + xx];
                            r += c.r * c.a; g += c.g * c.a; b += c.b * c.a; a += c.a; n++;
                        }

                    dst[y * w + x] = a == 0
                        ? new Color32(0, 0, 0, 0)
                        : new Color32((byte)(r / a), (byte)(g / a), (byte)(b / a), (byte)(a / n));
                }
            }
            return dst;
        }

        // =================================================================== jakość: ostrzenie, jasność/kontrast, dithering, kwantyzacja

        private static Color32[] Finish(Color32[] px, int w, int h, ImageEntry e, int step)
        {
            float sharp = e.Sharpen == 0f ? 0.25f : Mathf.Max(0f, e.Sharpen);
            if (sharp > 0.01f) px = Sharpen(px, w, h, sharp);

            float bright = e.Bright > 0f ? e.Bright : 1f;
            float contrast = e.Contrast > 0f ? e.Contrast : 1f;
            bool adjust = Mathf.Abs(bright - 1f) > 0.001f || Mathf.Abs(contrast - 1f) > 0.001f;
            bool dither = e.Dither > 0 && step > 1;

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    Color32 c = px[i];
                    if (c.a < 128) { px[i] = new Color32(0, 0, 0, 0); continue; }

                    float r = c.r, g = c.g, b = c.b;
                    if (adjust) { r = Adj(r, bright, contrast); g = Adj(g, bright, contrast); b = Adj(b, bright, contrast); }
                    if (dither)
                    {
                        // Ordered Bayer 4x4 dithering keeps the pattern stable between GIF frames.
                        float t = ((Bayer[(y & 3) * 4 + (x & 3)] + 0.5f) / 16f - 0.5f) * step;
                        r += t; g += t; b += t;
                    }
                    px[i] = new Color32(Q(r, step), Q(g, step), Q(b, step), 255);
                }
            }
            return px;
        }

        private static float Adj(float v, float bright, float contrast) => ((v / 255f * bright - 0.5f) * contrast + 0.5f) * 255f;

        private static byte Q(float v, int step)
        {
            int x = step > 1 ? Mathf.RoundToInt(v / step) * step : Mathf.RoundToInt(v);
            return (byte)Mathf.Clamp(x, 0, 255);
        }

        /// <summary>Subtle edge sharpening; transparent pixels are ignored.</summary>
        private static Color32[] Sharpen(Color32[] px, int w, int h, float amount)
        {
            var o = new Color32[px.Length];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    Color32 c = px[i];
                    if (c.a < 128) { o[i] = c; continue; }

                    float sr = 0, sg = 0, sb = 0; int n = 0;
                    if (x > 0 && px[i - 1].a >= 128) { sr += px[i - 1].r; sg += px[i - 1].g; sb += px[i - 1].b; n++; }
                    if (x < w - 1 && px[i + 1].a >= 128) { sr += px[i + 1].r; sg += px[i + 1].g; sb += px[i + 1].b; n++; }
                    if (y > 0 && px[i - w].a >= 128) { sr += px[i - w].r; sg += px[i - w].g; sb += px[i - w].b; n++; }
                    if (y < h - 1 && px[i + w].a >= 128) { sr += px[i + w].r; sg += px[i + w].g; sb += px[i + w].b; n++; }

                    if (n == 0) { o[i] = c; continue; }
                    o[i] = new Color32(
                        (byte)Mathf.Clamp(Mathf.RoundToInt(c.r + amount * (c.r - sr / n)), 0, 255),
                        (byte)Mathf.Clamp(Mathf.RoundToInt(c.g + amount * (c.g - sg / n)), 0, 255),
                        (byte)Mathf.Clamp(Mathf.RoundToInt(c.b + amount * (c.b - sb / n)), 0, 255),
                        c.a);
                }
            }
            return o;
        }

        private static bool IsImage(string p)
        {
            string x = Path.GetExtension(p).ToLowerInvariant();
            return x == ".png" || x == ".jpg" || x == ".jpeg" || x == ".gif";
        }
    }

    // ------------------------------------------------------------------ komenda

    [CommandHandler(typeof(RemoteAdminCommandHandler))]
    public class ImgCommand : ICommand
    {
        public string Command => "img";
        public string[] Aliases => new[] { "imagewall" };
        public string Description =>
            "img files | set <file> [width] [pixel-size] [fps] [options] | here <file> ... | grab <name> [distance] | drop | list | info <name> | " +
            "room | status | nudge <name> <up|down|left|right|forward|back> [m] | rotate <name> <yaw> [pitch] [roll] | scale <name> <multiplier> | " +
            "style <name> [options] | hide <name> | show <name> | remove <name> | reload. " +
            "Options: name=x q=1 tol=6 dither=0/1 sharp=0.25 b=1 c=1 two=0/1 abs=1";

        private static bool Allowed(Player p)
        {
            if (p == null || !p.RemoteAdminAccess) return false;
            var cfg = ImageWallPlugin.Instance?.Config;
            return cfg == null || cfg.AllowedUserIds == null || cfg.AllowedUserIds.Count == 0 || cfg.AllowedUserIds.Contains(p.UserId);
        }

        private static bool TryF(string s, out float v) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);

        public bool Execute(ArraySegment<string> args, ICommandSender sender, out string response)
        {
            Player p = Player.Get(sender);
            if (!Allowed(p)) { response = "Permission denied."; return false; }

            // Separate named key=value options from positional arguments.
            var opts = new Dictionary<string, string>();
            var a = new List<string>();
            foreach (var t in args)
            {
                int eq = t.IndexOf('=');
                if (eq > 0)
                {
                    string k = t.Substring(0, eq).ToLowerInvariant();
                    if (k == "name") k = "nazwa";
                    if (k == "2s" || k == "two" || k == "two-sided" || k == "twosided") k = "dwustronny";
                    opts[k] = t.Substring(eq + 1);
                }
                else a.Add(t);
            }
            if (a.Count == 0) { response = Description; return false; }

            string cmd = a[0].ToLowerInvariant();
            try
            {
                return Dispatch(cmd, a, opts, p, out response);
            }
            catch (Exception ex)
            {
                LabApi.Features.Console.Logger.Error($"[ImageWall] command '{cmd}': {ex}");
                response = "Command failed (see the server log for details): " + ex.Message;
                return false;
            }
        }

        private bool Dispatch(string cmd, List<string> a, Dictionary<string, string> opts, Player p, out string response)
        {
            switch (cmd)
            {
                case "files":
                    var files = ImageManager.ListFiles().ToList();
                    response = files.Count == 0 ? "The images folder is empty: " + ImageWallPlugin.Instance.ImagesDir : string.Join("\n", files);
                    return true;

                case "set":
                case "here":
                    if (a.Count < 2) { response = "Usage: img " + cmd + " <file> [width=32] [pixel-size=0.08] [fps=0] [options]"; return false; }
                    int w = a.Count > 2 && int.TryParse(a[2], out var ww) ? ww : 32;
                    float s = a.Count > 3 && TryF(a[3], out var ss) ? ss : 0.08f;
                    float fps = a.Count > 4 && TryF(a[4], out var ff) ? ff : 0f;
                    response = ImageManager.Place(p, a[1], w, s, fps, cmd == "here", opts);
                    return true;

                case "grab":
                    if (a.Count < 2) { response = "Usage: img grab <name> [distance=2.5]"; return false; }
                    float gd = a.Count > 2 && TryF(a[2], out var gdd) ? gdd : 2.5f;
                    response = ImageManager.StartGrab(p, a[1], gd);
                    return true;

                case "drop":
                    response = ImageManager.Drop(p);
                    return true;

                case "list":
                    var list = ImageManager.Load().Entries;
                    response = list.Count == 0 ? "No images are saved." : string.Join("\n", list.Select(ImageManager.Describe));
                    return true;

                case "info":
                    if (a.Count < 2) { response = "Usage: img info <name>"; return false; }
                    response = ImageManager.Info(a[1]);
                    return true;

                case "room":
                    response = ImageManager.RoomInfo(p);
                    return true;

                case "status":
                    response = ImageManager.Status();
                    return true;

                case "remove":
                    if (a.Count < 2) { response = "Usage: img remove <name>"; return false; }
                    response = ImageManager.Remove(a[1]);
                    return true;

                case "reload":
                    ImageManager.ReloadAll();
                    response = "Reloading all images from disk; this may take a while. Check 'img status' for progress.";
                    return true;

                case "hide":
                case "show":
                    if (a.Count < 2) { response = "Usage: img " + cmd + " <name>"; return false; }
                    bool hide = cmd == "hide";
                    response = ImageManager.Modify(a[1], e => { e.Hidden = hide; return null; });
                    return true;

                case "style":
                    if (a.Count < 2) { response = "Usage: img style <name> q=1 tol=6 dither=1 sharp=0.5 b=1.1 c=1.1 two=1"; return false; }
                    response = ImageManager.Modify(a[1], e => { ImageManager.ApplyOpts(e, opts); return null; });
                    return true;

                case "scale":
                    if (a.Count < 3 || !TryF(a[2], out var factor) || factor <= 0f) { response = "Usage: img scale <name> <multiplier>, e.g. 1.5 (larger) or 0.5 (smaller)."; return false; }
                    response = ImageManager.Modify(a[1], e => { e.PixelSize = Mathf.Clamp(e.PixelSize * factor, 0.005f, 1f); return null; });
                    return true;

                case "nudge":
                    if (a.Count < 3) { response = "Usage: img nudge <name> <up|down|left|right|forward|back> [meters=0.1]"; return false; }
                    Vector3 axis;
                    switch (a[2].ToLowerInvariant())
                    {
                        case "gora": case "góra": case "up": axis = Vector3.up; break;
                        case "dol": case "dół": case "down": axis = Vector3.down; break;
                        case "prawo": case "right": axis = Vector3.right; break;
                        case "lewo": case "left": axis = Vector3.left; break;
                        case "przod": case "przód": case "forward": axis = new Vector3(0, 0, -1); break;   // w stronę patrzącego
                        case "tyl": case "tył": case "back": axis = new Vector3(0, 0, 1); break;
                        default: response = "Directions: up, down, left, right, forward, back"; return false;
                    }
                    float dist = a.Count > 3 && TryF(a[3], out var dd) ? dd : 0.1f;
                    response = ImageManager.Modify(a[1], e =>
                    {
                        if (!ImageManager.GetFrame(e, out var o, out var r)) return "Room missing this round; cannot move the image.";
                        return ImageManager.ReframeEntry(e, o + r * (axis * dist), r);
                    });
                    return true;

                case "rotate":
                    if (a.Count < 3) { response = "Usage: img rotate <name> <yaw> [pitch] [roll] (degrees, around the image axes)."; return false; }
                    float yaw = TryF(a[2], out var yy) ? yy : 0f;
                    float pitch = a.Count > 3 && TryF(a[3], out var pp) ? pp : 0f;
                    float roll = a.Count > 4 && TryF(a[4], out var rr) ? rr : 0f;
                    response = ImageManager.Modify(a[1], e =>
                    {
                        if (!ImageManager.GetFrame(e, out var o, out var r)) return "Room missing this round; cannot rotate the image.";
                        return ImageManager.ReframeEntry(e, o, r * Quaternion.Euler(pitch, yaw, roll));
                    });
                    return true;

                default:
                    response = Description;
                    return false;
            }
        }
    }
}
