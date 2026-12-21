// FPS du jeu au premier plan, via PresentMon (Intel, libre) lance en arriere-plan.
// PresentMon.exe doit etre a cote de Moniteur.exe. Necessite les droits admin.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

static class Fps
{
    static Process pm;
    static IntPtr job;
    static readonly object verrou = new object();
    // horodatages (ms) des images recues, par processus
    static readonly Dictionary<int, Queue<long>> images = new Dictionary<int, Queue<long>>();
    static readonly Stopwatch horloge = Stopwatch.StartNew();
    static readonly int monPid = Process.GetCurrentProcess().Id;
    // Applis qui ne sont pas des jeux : jamais de FPS ni de nom affiche pour elles
    static readonly HashSet<string> ignores = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // Windows
        "explorer", "dwm", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "TextInputHost", "ApplicationFrameHost", "SystemSettings", "Taskmgr", "LockApp",
        // ce moniteur et Claude
        "Moniteur", "MoniteurTest", "Claude",
        // navigateurs
        "chrome", "msedge", "msedgewebview2", "firefox", "opera", "opera_gx", "brave", "vivaldi", "iexplore", "arc",
        // discussion / musique / video / streaming
        "Discord", "DiscordPTB", "DiscordCanary", "Spotify", "Teams", "ms-teams", "Zoom", "Telegram", "WhatsApp", "Slack",
        "vlc", "mpc-hc64", "mpc-be64", "PotPlayerMini64", "wmplayer", "Microsoft.Media.Player", "obs64", "obs32", "streamlabs",
        // lanceurs de jeux
        "steam", "steamwebhelper", "EADesktop", "EABackgroundService", "Origin", "EpicGamesLauncher", "UbisoftConnect", "upc",
        "Battle.net", "GalaxyClient", "RiotClientServices", "RiotClientUx", "XboxPcApp", "GamingServices", "RadeonSoftware", "AMDRSServ",
        // logiciels vendus ou ranges comme des jeux
        "wallpaper32", "wallpaper64", "blender", "UnrealEditor", "vrmonitor", "vrserver"
    };

    // ---- Jeu ou simple application ? ----
    // Seuls les jeux reconnus ont droit aux FPS. Un programme est un jeu si :
    //   1. l'utilisateur l'a ajoute dans parametres.ini (jeux = ...), ou
    //   2. Windows l'a lui-meme reconnu comme jeu (liste de la Game Bar), ou
    //   3. il est range dans le dossier de jeux d'une boutique (Steam, Epic, EA, Ubisoft, GOG, Xbox...).
    // Une appli 3D (Bambu Studio, SOLIDWORKS...) affiche aussi des images en continu : le nombre d'images ne suffit pas.
    static readonly string[] dossiersJeux =
    {
        @"\steamapps\common\", @"\Epic Games\", @"\EA Games\", @"\Origin Games\", @"\Ubisoft Game Launcher\games\",
        @"\GOG Galaxy\Games\", @"\GOG Games\", @"\XboxGames\", @"\Riot Games\", @"\Rockstar Games\",
        @"\WindowsApps\Microsoft.Minecraft", @"\runtime\java-runtime-"
    };
    static readonly string[] dossiersExclus =
    {
        @"\Launcher\", @"\Social Club\", @"\Riot Client\", @"\DirectXRedist\", @"\Epic Games\UE_", @"\Steamworks Shared\", @"\Minecraft Launcher\"
    };
    static HashSet<string> ajoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    static HashSet<string> exclus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    static HashSet<string> jeuxWindows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    static long relireJeuxA = 0;

    static HashSet<string> Liste(string s)
    {
        var h = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string brut in (s ?? "").Split(',', ';'))
        {
            string n = brut.Trim();
            if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - 4);
            if (n.Length > 0) h.Add(n);
        }
        return h;
    }

    // Jeux que Windows a reconnus (relu toutes les 30 s : un nouveau jeu y apparait au premier lancement)
    static void LireJeuxWindows()
    {
        if (horloge.ElapsedMilliseconds < relireJeuxA) return;
        relireJeuxA = horloge.ElapsedMilliseconds + 30000;
        var h = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using (var racine = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore\Children"))
            {
                if (racine == null) return;
                foreach (string n in racine.GetSubKeyNames())
                    using (var k = racine.OpenSubKey(n))
                    {
                        string p = k == null ? null : k.GetValue("MatchedExeFullPath") as string;
                        if (!string.IsNullOrEmpty(p)) h.Add(p);
                    }
            }
            jeuxWindows = h;
        }
        catch { }
    }

    static bool EstUnJeu(string nomProcessus, string chemin)
    {
        if (exclus.Contains(nomProcessus)) return false;
        if (ajoutes.Contains(nomProcessus)) return true;
        if (ignores.Contains(nomProcessus) || string.IsNullOrEmpty(chemin)) return false;
        LireJeuxWindows();
        if (jeuxWindows.Contains(chemin)) return true;
        foreach (string d in dossiersExclus) if (chemin.IndexOf(d, StringComparison.OrdinalIgnoreCase) >= 0) return false;
        foreach (string d in dossiersJeux) if (chemin.IndexOf(d, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint acces, bool heriter, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, uint flags, System.Text.StringBuilder s, ref uint taille);

    // Chemin de l'exe avec le droit minimal (0x1000) : marche aussi pour les jeux proteges par un anti-triche
    static string CheminProcessus(uint pid)
    {
        IntPtr h = OpenProcess(0x1000, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new System.Text.StringBuilder(1024);
            uint n = (uint)sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int max);

    public static void Demarrer()
    {
        try
        {
            string exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PresentMon.exe");
            if (!File.Exists(exe)) return;
            var prm = Parametres.Charger();
            ajoutes = Liste(prm.Jeux);
            exclus = Liste(prm.Ignorer);
            var psi = new ProcessStartInfo(exe,
                "--output_stdout --no_console_stats --v1_metrics --session_name MoniteurFPS --stop_existing_session --no_track_input --no_track_gpu --no_track_display --exclude dwm.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            pm = Process.Start(psi);
            AttacherAuJob(pm);
            pm.ErrorDataReceived += (s, e) => { };
            pm.BeginErrorReadLine();
            var t = new Thread(Lire) { IsBackground = true };
            t.Start();
        }
        catch { pm = null; }
    }

    public static void Arreter()
    {
        try { if (pm != null && !pm.HasExited) pm.Kill(); } catch { }
    }

    static void Lire()
    {
        int colApp = -1, colPid = -1;
        string ligne;
        try
        {
            while ((ligne = pm.StandardOutput.ReadLine()) != null)
            {
                string[] c = ligne.Split(',');
                if (colPid < 0)
                {
                    for (int i = 0; i < c.Length; i++)
                    {
                        if (c[i].Equals("ProcessID", StringComparison.OrdinalIgnoreCase)) colPid = i;
                        if (c[i].Equals("Application", StringComparison.OrdinalIgnoreCase)) colApp = i;
                    }
                    continue;
                }
                int pid;
                if (c.Length <= colPid || !int.TryParse(c[colPid], out pid)) continue;
                long maintenant = horloge.ElapsedMilliseconds;
                lock (verrou)
                {
                    Queue<long> q;
                    if (!images.TryGetValue(pid, out q)) { q = new Queue<long>(); images[pid] = q; }
                    q.Enqueue(maintenant);
                    while (q.Count > 0 && maintenant - q.Peek() > 1000) q.Dequeue();
                }
            }
        }
        catch { }
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    // Nombre d'images affichees dans la derniere seconde par l'application au premier plan
    public static float? Lire1s(out string nom)
    {
        nom = null;
        if (pm == null) return null;
        uint pid;
        IntPtr fenetre = GetForegroundWindow();
        GetWindowThreadProcessId(fenetre, out pid);
        if (pid == 0 || pid == monPid) return null;
        string nomProcessus;
        try { nomProcessus = Process.GetProcessById((int)pid).ProcessName; } catch { return null; }
        if (!EstUnJeu(nomProcessus, CheminProcessus(pid))) return null;
        // nom du jeu : titre de la fenetre, sinon nom du programme
        var sb = new System.Text.StringBuilder(256);
        GetWindowText(fenetre, sb, sb.Capacity);
        string titre = sb.ToString().Trim();
        nom = titre.Length > 0 ? titre : nomProcessus;
        long maintenant = horloge.ElapsedMilliseconds;
        lock (verrou)
        {
            // nettoyage des processus inactifs
            var morts = new List<int>();
            foreach (var kv in images)
            {
                while (kv.Value.Count > 0 && maintenant - kv.Value.Peek() > 1000) kv.Value.Dequeue();
                if (kv.Value.Count == 0) morts.Add(kv.Key);
            }
            foreach (int m in morts) images.Remove(m);

            Queue<long> q;
            if (!images.TryGetValue((int)pid, out q) || q.Count < 5) return null;
            return q.Count;
        }
    }

    // --- Job Windows : PresentMon se ferme automatiquement avec le moniteur ---
    [StructLayout(LayoutKind.Sequential)]
    struct BASIC { public long a, b; public uint LimitFlags; public UIntPtr c, d; public uint e; public UIntPtr f; public uint g, h; }
    [StructLayout(LayoutKind.Sequential)]
    struct IOC { public ulong a, b, c, d, e, f; }
    [StructLayout(LayoutKind.Sequential)]
    struct EXTENDED { public BASIC Basic; public IOC Io; public UIntPtr a, b, c, d; }
    [DllImport("kernel32.dll")] static extern IntPtr CreateJobObject(IntPtr a, string nom);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int classe, ref EXTENDED info, int taille);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    static void AttacherAuJob(Process p)
    {
        job = CreateJobObject(IntPtr.Zero, null);
        var info = new EXTENDED();
        info.Basic.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        SetInformationJobObject(job, 9, ref info, Marshal.SizeOf(typeof(EXTENDED)));
        AssignProcessToJobObject(job, p.Handle);
    }
}
