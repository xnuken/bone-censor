using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;

// Moodles' own tuples, with its enums (StatusType, ChainTrigger) as the ints
// they are: Dalamud converts between the two through JSON.
using MoodleStatusInfo = (
    int Version, System.Guid GUID, int IconID, string Title, string Description, string CustomVFXPath,
    long ExpireTicks, int Type, int Stacks, int StackSteps, uint Modifiers, System.Guid ChainedStatus,
    int ChainTrigger, string Applier, string Dispeller, bool Permanent);
using MoodleListing = (System.Guid ID, uint IconID, string FullPath, string Title);

namespace BoneCensor;

/// The Moodles plugin, through the calls it offers other plugins. Nothing
/// here calls Moodles while Configuration.Moodles.Enabled is off. Calls are
/// made from the draw thread only, once a frame at most for each kind,
/// never from inside the renderer: it reads what was fetched.
internal sealed class MoodlesIpc : IDisposable
{
    /// The version of Moodles' calls this was written for.
    private const int ApiVersion = 4;

    /// How long a character's moodles are trusted before being read again,
    /// unless Moodles says they changed sooner.
    private const long FreshMs = 1500;

    /// Characters whose moodles are read in one frame, at most.
    private const int ReadsPerFrame = 6;

    private readonly Configuration cfg;

    /// Moodles' calls, made the first time the integration is turned on.
    private sealed class Gates
    {
        public readonly ICallGateSubscriber<int> Version;
        public readonly ICallGateSubscriber<object> Ready;
        public readonly ICallGateSubscriber<object> Unloading;
        public readonly ICallGateSubscriber<nint, object> Modified;
        public readonly ICallGateSubscriber<nint, List<MoodleStatusInfo>> InfoByPtr;
        public readonly ICallGateSubscriber<List<MoodleStatusInfo>> ClientInfo;
        public readonly ICallGateSubscriber<List<MoodleListing>> Registered;
        public readonly ICallGateSubscriber<Guid, nint, object> AddByPtr;
        public readonly ICallGateSubscriber<List<Guid>, nint, object> RemoveByPtr;
        public readonly ICallGateSubscriber<MoodleStatusInfo, nint, object> AddDataByPtr;
        public readonly ICallGateSubscriber<Guid, MoodleStatusInfo> StatusInfo;

        public Gates()
        {
            var pi = Svc.Pi;
            Version     = pi.GetIpcSubscriber<int>("Moodles.Version");
            Ready       = pi.GetIpcSubscriber<object>("Moodles.Ready");
            Unloading   = pi.GetIpcSubscriber<object>("Moodles.Unloading");
            Modified    = pi.GetIpcSubscriber<nint, object>("Moodles.StatusManagerModified");
            InfoByPtr   = pi.GetIpcSubscriber<nint, List<MoodleStatusInfo>>("Moodles.GetStatusManagerInfoByPtrV2");
            ClientInfo  = pi.GetIpcSubscriber<List<MoodleStatusInfo>>("Moodles.GetClientStatusManagerInfoV2");
            Registered  = pi.GetIpcSubscriber<List<MoodleListing>>("Moodles.GetRegisteredMoodlesV2");
            AddByPtr    = pi.GetIpcSubscriber<Guid, nint, object>("Moodles.AddOrUpdateMoodleByPtrV2");
            RemoveByPtr = pi.GetIpcSubscriber<List<Guid>, nint, object>("Moodles.RemoveMoodlesByPtrV2");
            AddDataByPtr = pi.GetIpcSubscriber<MoodleStatusInfo, nint, object>("Moodles.AddOrUpdateMoodleByDataByPtrV2");
            StatusInfo  = pi.GetIpcSubscriber<Guid, MoodleStatusInfo>("Moodles.GetStatusInfoV2");
        }
    }

    private Gates? gates;

    private bool subscribed;
    private bool found;
    private long nextCheck;

    private readonly record struct Entry(ulong Id, long At, string[] Titles);

    private readonly Dictionary<nint, Entry> seen = new();
    private readonly Dictionary<nint, ulong> wanted = new();
    private readonly ConcurrentQueue<nint> changed = new();
    private long nextPrune;

    private List<(Guid Id, string Title)> mine = new();
    private long? mineAt;   // when `mine` was read; null: not yet

    /// Why Moodles isn't usable right now, or empty when it is.
    public string Problem { get; private set; } = "Moodles hasn't been looked for yet";

    public MoodlesIpc(Configuration cfg) => this.cfg = cfg;

    /// Moodles answered, with calls this understands. Stays as last found
    /// while the integration is off, so what BoneCensor put on you can
    /// still be taken off.
    public bool Ready => found && gates != null;

    /// Turned on, and Moodles is there.
    public bool Active => cfg.Moodles.Enabled && Ready;

    /// Once a frame, from the draw thread: notices Moodles coming and going,
    /// and reads the moodles of characters the renderer asked about.
    public void Update()
    {
        if (!cfg.Moodles.Enabled)
        {
            if (subscribed) Stop();
            return;
        }

        if (!subscribed) Start();

        var now = Environment.TickCount64;
        if (!found && now >= nextCheck) Check(now);
        if (!found) return;

        while (changed.TryDequeue(out var addr)) seen.Remove(addr);

        var reads = 0;
        List<nint>? done = null;
        foreach (var (addr, id) in wanted)
        {
            if (reads++ >= ReadsPerFrame) break;
            (done ??= new List<nint>()).Add(addr);

            // Only a character that's still there: Moodles reads the
            // address it's given as a character.
            if (Svc.Objects.SearchById(id) is not ICharacter chr || chr.Address != addr) continue;

            var list = Call(() => gates!.InfoByPtr.InvokeFunc(addr));
            if (list == null) return;
            seen[addr] = new Entry(id, now, Titles(list));
        }

        if (done != null)
            foreach (var addr in done) wanted.Remove(addr);

        if (now >= nextPrune)
        {
            nextPrune = now + 10_000;
            List<nint>? old = null;
            foreach (var (addr, e) in seen)
                if (now - e.At > 30_000) (old ??= new List<nint>()).Add(addr);
            if (old != null) foreach (var addr in old) seen.Remove(addr);
        }
    }

    /// The titles of the moodles `chr` shows, as last read; empty until
    /// they've been read. Asks for them to be read again when they're old.
    /// For the renderer: makes no calls itself.
    public IReadOnlyList<string> Showing(ICharacter chr)
    {
        if (!Active) return Array.Empty<string>();

        var addr = chr.Address;
        var id = chr.GameObjectId;
        var have = seen.TryGetValue(addr, out var e) && e.Id == id;
        if (!have || Environment.TickCount64 - e.At > FreshMs) wanted[addr] = id;
        return have ? e.Titles : Array.Empty<string>();
    }

    /// Your moodles now, by Id and title; null when they can't be read.
    public List<(Guid Id, string Title)>? Mine()
    {
        if (!Active || Svc.Objects.LocalPlayer == null) return null;
        var list = Call(() => gates!.ClientInfo.InvokeFunc());
        if (list == null) return null;

        var mine = new List<(Guid, string)>(list.Count);
        foreach (var m in list) mine.Add((m.GUID, MoodleMatch.Plain(m.Title)));
        return mine;
    }

    /// One of your saved moodles' title and description, as written
    /// (formatting tags and all); null when it isn't in your list.
    public (string Title, string Description)? Template(Guid id)
    {
        if (!Active || id == Guid.Empty) return null;
        var info = Call(() => gates!.StatusInfo.InvokeFunc(id));
        return info.GUID == id && info.Title is { Length: > 0 } ? (info.Title, info.Description ?? "") : null;
    }

    /// Puts on you, as `id`, a copy of your saved moodle `template` with
    /// this title and description, without a time limit. False when the
    /// template isn't there or Moodles couldn't be asked; Moodles can still
    /// refuse it (see MoodleWatch).
    public bool PutOnMeCopy(Guid template, Guid id, string title, string description)
    {
        if (!Ready || Svc.Objects.LocalPlayer is not { } me) return false;
        var info = Call(() => gates!.StatusInfo.InvokeFunc(template));
        if (info.GUID != template || info.Title is not { Length: > 0 }) return false;

        info.GUID = id;
        info.Title = title;
        info.Description = description;
        info.ExpireTicks = -1;
        info.ChainedStatus = Guid.Empty;
        info.Applier = PlayerKey.For(me) ?? "";
        info.Dispeller = "";
        info.Permanent = false;

        var addr = me.Address;
        return OnMe(me, () => Call(() => { gates!.AddDataByPtr.InvokeAction(info, addr); return true; }));
    }

    /// The moodles in your own Moodles list, to choose from, refreshed every
    /// few seconds while asked for.
    public IReadOnlyList<(Guid Id, string Title)> Saved()
    {
        if (!Active) return Array.Empty<(Guid, string)>();
        var now = Environment.TickCount64;
        if (mineAt is { } at && now - at < 3000) return mine;
        mineAt = now;

        var list = Call(() => gates!.Registered.InvokeFunc());
        if (list == null) return mine;

        if (list.Count != mine.Count) Svc.Log.Information($"[BoneCensor] Read {list.Count} moodles from your Moodles list");
        mine = new List<(Guid, string)>(list.Count);
        foreach (var m in list) mine.Add((m.ID, MoodleMatch.Plain(m.Title)));
        mine.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
        return mine;
    }

    /// Puts one of your own moodles on you. False when it couldn't be asked.
    public bool PutOnMe(Guid id)
    {
        if (!Ready || Svc.Objects.LocalPlayer is not { } me) return false;
        var addr = me.Address;
        return OnMe(me, () => Call(() => { gates!.AddByPtr.InvokeAction(id, addr); return true; }));
    }

    /// Takes one of your moodles off you. False when it couldn't be asked.
    public bool TakeOffMe(Guid id)
    {
        if (!Ready || Svc.Objects.LocalPlayer is not { } me) return false;
        var addr = me.Address;
        return OnMe(me, () => Call(() => { gates!.RemoveByPtr.InvokeAction(new List<Guid> { id }, addr); return true; }));
    }

    /// Keeps your moodles from being deleted for it (MoodlesFlagFix), while
    /// that's on.
    public readonly MoodlesFlagFix Fix = new();

    private bool OnMe(Dalamud.Game.ClientState.Objects.Types.ICharacter me, Func<bool> call)
        => cfg.Moodles.KeepMyMoodles && PlayerKey.For(me) is { } key ? Fix.Around(key, call) : call();

    private static string[] Titles(List<MoodleStatusInfo> list)
    {
        var titles = new string[list.Count];
        for (var i = 0; i < list.Count; i++) titles[i] = MoodleMatch.Plain(list[i].Title);
        return titles;
    }

    /// A call to Moodles; on failure, Moodles is treated as gone and looked
    /// for again in a few seconds.
    private T? Call<T>(Func<T> call)
    {
        try
        {
            return call();
        }
        catch (Exception ex)
        {
            Lost(ex is IpcNotReadyError ? "Moodles isn't loaded" : $"a call to Moodles failed: {ex.Message}");
            if (ex is not IpcNotReadyError) Svc.Log.Warning(ex, "[BoneCensor] Moodles call failed");
            return default;
        }
    }

    private void Check(long now)
    {
        nextCheck = now + 5000;
        try
        {
            var v = gates!.Version.InvokeFunc();
            if (v < ApiVersion)
            {
                Problem = $"this Moodles is too old (its calls are version {v}, this needs {ApiVersion})";
                return;
            }

            found = true;
            Problem = string.Empty;
            Svc.Log.Information($"[BoneCensor] Moodles found (calls version {v})");
        }
        catch (IpcNotReadyError)
        {
            Problem = "Moodles isn't installed or loaded";
        }
        catch (Exception ex)
        {
            Problem = $"Moodles didn't answer: {ex.Message}";
        }
    }

    private void Lost(string why)
    {
        found = false;
        Problem = why;
        nextCheck = Environment.TickCount64 + 5000;
        Forget();
    }

    private void Forget()
    {
        seen.Clear();
        wanted.Clear();
        changed.Clear();
        mine = new List<(Guid, string)>();
        mineAt = null;
    }

    private void OnReady() => nextCheck = 0;

    private void OnUnloading() => Lost("Moodles was unloaded");

    private void OnModified(nint addr) => changed.Enqueue(addr);

    private void Start()
    {
        gates ??= new Gates();
        subscribed = true;
        nextCheck = 0;
        gates.Ready.Subscribe(OnReady);
        gates.Unloading.Subscribe(OnUnloading);
        gates.Modified.Subscribe(OnModified);
    }

    /// Stops listening to Moodles; Ready stays as it was (see Ready).
    private void Stop()
    {
        subscribed = false;
        gates!.Ready.Unsubscribe(OnReady);
        gates.Unloading.Unsubscribe(OnUnloading);
        gates.Modified.Unsubscribe(OnModified);
        Forget();
    }

    public void Dispose()
    {
        if (subscribed) Stop();
    }
}
