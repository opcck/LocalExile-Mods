using System.Runtime.CompilerServices;
using GameServer.Core.Protocol.Instance;
using GameServer.Modules.CosmeticsAndPets;
using GameServer.Modding;

public sealed class PetLootMod : IMod
{
    public sealed record Profile(bool Enabled, bool Gold, int Range, bool CommonCurrency, Dictionary<string, int> Rules)
    {
        public double MovementSpeed { get; init; } = 2;
        public bool AllCurrency { get; init; }
        public bool DivinationCards { get; init; }
        public bool MapFragments { get; init; }
        public bool StoreInStash { get; init; }
    }
    public sealed record Choices(bool Enabled, bool Gold, int Range, bool CommonCurrency,
        Dictionary<string, int> Rules, Dictionary<string, Profile> Profiles)
    {
        public double MovementSpeed { get; init; } = 2;
        public bool AllCurrency { get; init; }
        public bool DivinationCards { get; init; }
        public bool MapFragments { get; init; }
        public bool StoreInStash { get; init; }
    }

    static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
    {
        "Chaos Orb", "Divine Orb", "Exalted Orb", "Mirror of Kalandra", "Orb of Annulment",
        "Orb of Alteration", "Orb of Alchemy", "Orb of Augmentation", "Orb of Chance", "Orb of Transmutation",
        "Orb of Fusing", "Chromatic Orb", "Jeweller's Orb", "Orb of Regret", "Orb of Scouring",
        "Regal Orb", "Blessed Orb", "Vaal Orb", "Gemcutter's Prism", "Glassblower's Bauble"
    };
    readonly object choicesGate = new();
    readonly ConditionalWeakTable<Player, RunState> states = new();
    IModContext mod = null!;
    Choices choices = null!;

    sealed class RunState
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal readonly Dictionary<uint, double> RetryAfter = [];
        internal uint? Item, Pet;
        internal double Seconds, Started;
    }

    public void Load(IModContext context)
    {
        mod = context;
        var loaded = mod.Settings<Choices>();
        // A hand-edited settings file gets the same 0.25-10 range /petloot speed and Waypoint enforce.
        choices = loaded with { Rules = Normalize(loaded.Rules), MovementSpeed = Speed(loaded.MovementSpeed),
            Profiles = loaded.Profiles.ToDictionary(p => p.Key,
                p => p.Value with { Rules = Normalize(p.Value.Rules), MovementSpeed = Speed(p.Value.MovementSpeed) }) };
        GameEvents.AreaTick.Add(mod.Manifest.Id, GameEvents.Always(Tick));
        GameEvents.MovementSpeed.Add(mod.Manifest.Id, (player, id, speed) =>
        {
            if (!mod.Lifetime.IsActive) return speed;
            lock (player.Pets)
                return player.Pets.ContainsKey(id) ? speed * ProfileOf(player).MovementSpeed : speed;
        });
        GameEvents.Command(mod.Manifest.Id, "petloot", "/petloot [on|off|toggle|list|nearby|gold|common|stash|range|speed|allow|block|remove|reset]", Command);
        mod.Log("opt-in pet pickup; /petloot for this character's rules.");
    }

    static string Key(Player player) => string.Join("|", new[] { player.Character.Account ?? "", player.Character.League ?? "Standard", Program.CharacterName(player) }
        .Select(Uri.EscapeDataString));

    static double Speed(double value) => double.IsFinite(value) ? Math.Clamp(value, .25, 10) : 2;

    static Dictionary<string, int> Normalize(Dictionary<string, int> rules)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in rules) result[key] = value;
        return result;
    }

    Profile ProfileOf(Player player)
    {
        lock (choicesGate)
            return choices.Profiles.GetValueOrDefault(Key(player))
                ?? new(choices.Enabled, choices.Gold, choices.Range, choices.CommonCurrency, choices.Rules)
                    {
                        MovementSpeed = choices.MovementSpeed, AllCurrency = choices.AllCurrency,
                        DivinationCards = choices.DivinationCards, MapFragments = choices.MapFragments,
                        StoreInStash = choices.StoreInStash,
                    };
    }

    sealed record Candidate(uint Id, WorldItemObject Item, ItemCatalog.BaseType Type);
    sealed record StashPickup(AccountStash Stash, int Tab, AccountStash.Stacking Stacked, uint RestId = 0, WorldItemObject? Rest = null);

    static StashPickup? TakeToAffinityStash(Player player, uint id, WorldItemObject ground)
    {
        var origin = player.Instance.Ground.Origin(id);
        if ((!origin.Shared && !ReferenceEquals(origin.By, player)) || Game.HardcoreProgressBlocked(player)) return null;
        if (player.Instance.Ground.AllocatedToOther(id, player)) return null;
        if (Game.IsGold(ground) || Game.ShapeOf(ground.Item) is not { MaxStack: > 1 }) return null;

        var stash = Game.PersonalStashOf(player);
        if (stash.FindAffinityTab(ground.Item, Game.ShapeOf) is not int tab) return null;

        var held = player.Instance.Ground.AllocationOf(id);
        if (player.Instance.Ground.Take(id, ground) is null) return null;

        var stacked = Game.KeepOnGroundIfNotSaved(player, ground,
            () => stash.AddStacked(tab, ground.Item, Game.ShapeOf, out _), id);
        if (stacked is null || !stacked.Any)
        {
            player.Instance.Ground.Restore(id, ground, origin.By, origin.Shared, held);
            return null;
        }

        WorldItemObject? rest = null;
        uint restId = 0;
        if (stacked.Left > 0)
        {
            rest = ground with { Item = ground.Item with { StackSize = (ushort)stacked.Left } };
            restId = player.Instance.Ground.Add(rest, origin.By, shared: origin.Shared, justDropped: false);
            player.Instance.Ground.Allocate(restId, held);
        }
        return new(stash, tab, stacked, restId, rest);
    }

    static async Task SendStashPickup(Player player, uint id, StashPickup pickup)
    {
        if (pickup.Rest is { } rest)
            await Game.SendWorldCreate(player, pickup.RestId,
                InstanceEntities.CreateObject(pickup.RestId, InstanceEntities.ObjectTypeHash(WorldItemObject.MetadataPath),
                    Game.GroundBlob(player, pickup.RestId, rest, justDropped: false)),
                $"0x02bb create remainder 0x{pickup.RestId:x} from 0x{id:x}");
        await Game.SendWorldRemoval(player, id, $"0x02bd remove world item 0x{id:x} (petloot affinity stash)");
        if (player.StashOpened)
        {
            uint[] gone = [.. pickup.Stacked.Changed.Select(i => i.Id)];
            InventoryItem[] now = [.. pickup.Stacked.Changed, .. pickup.Stacked.Added];
            await Game.SendTabChange(player, pickup.Stash, pickup.Tab, gone, now,
                $"0x00bf petloot affinity stash tab {pickup.Tab}");
        }
    }

    bool Active(Player player) => mod.Lifetime.IsActive && Game.CurrentGameRules && !player.Closed
        && !player.LeavingArea && !player.Paused && player.Connection.PlayerSent && player.PlayerLife > 0 && !player.RageRetired
        && Program.ModulesFor(player).Contains("Game") && Program.ModulesFor(player).Contains("Cosmetics")
        && !Game.HardcoreProgressBlocked(player) && GameEvents.AllowsLoot(player);

    static bool Visible(Player player, uint id)
    {
        var origin = player.Instance.Ground.Origin(id);
        return origin.Shared || ReferenceEquals(origin.By, player);
    }

    static Candidate[] Nearby(Player player, Profile profile)
    {
        var pos = player.Walk.Position(player.Clock.Elapsed.TotalSeconds);
        var items = Game.ItemsFor(player);
        var nearby = new List<Candidate>();
        foreach (var (id, item) in player.Instance.Ground.Within(pos.X, pos.Y, Math.Clamp(profile.Range, 5, 100), _ => true))
            if (Visible(player, id) && items.ByHash(item.Item.TypeHash) is { } type)
                nearby.Add(new(id, item, type));
        return nearby.ToArray();
    }

    static bool Accept(Candidate drop, Profile profile)
    {
        bool gold = Game.IsGold(drop.Item);
        if (!profile.Enabled || drop.Item.PlayerDropped || drop.Type.Quest is not null
            || (gold ? !profile.Gold : drop.Type.MaxStack <= 1)) return false;
        if (!profile.Rules.TryGetValue(drop.Type.Id, out int minimum)
            && !profile.Rules.TryGetValue(drop.Type.Name, out minimum))
        {
            bool selected = gold || profile.CommonCurrency && Common.Contains(drop.Type.Name)
                || drop.Type.Class switch
                {
                    "StackableCurrency" => profile.AllCurrency,
                    "DivinationCard" => profile.DivinationCards,
                    "MapFragment" => profile.MapFragments,
                    _ => false,
                };
            minimum = selected ? 1 : 0;
        }
        return minimum > 0 && drop.Item.Item.StackSize >= minimum;
    }

    async Task Release(Player player, RunState state)
    {
        uint? pet = state.Pet;
        state.Item = state.Pet = null;
        if (pet is uint id && Active(player))
            await CosmeticsFeature.WalkPetTo(player, id, player.Walk.Position(player.Clock.Elapsed.TotalSeconds), () => Active(player));
    }

    static Candidate? FindTarget(Player player, RunState state, Profile profile)
    {
        double now = player.Clock.Elapsed.TotalSeconds;
        var from = player.Walk.Position(now);
        lock (player.Pets)
        {
            if (state.Pet is uint id && player.Pets.TryGetValue(id, out var pet))
                from = pet.Walk.Position(now);
            else
                state.Item = state.Pet = null;
        }

        Candidate? nearest = null;
        double nearestDistance = double.PositiveInfinity;
        foreach (var drop in Nearby(player, profile))
        {
            if (!Accept(drop, profile) || state.RetryAfter.ContainsKey(drop.Id)) continue;
            if (drop.Id == state.Item) return drop;
            double distance = Distance(from.X, from.Y, drop.Item.GridX, drop.Item.GridY);
            if (distance < nearestDistance) { nearestDistance = distance; nearest = drop; }
        }
        return nearest;
    }

    async Task<bool> StartWalk(Player player, RunState state, Candidate drop)
    {
        var to = (X: drop.Item.GridX, Y: drop.Item.GridY);
        double now = player.Clock.Elapsed.TotalSeconds;
        uint collector;
        lock (player.Pets)
        {
            if (player.Pets.Count == 0) { state.Item = state.Pet = null; return false; }
            collector = state.Pet is uint id && player.Pets.ContainsKey(id) ? id
                : player.Pets.MinBy(p => { var pos = p.Value.Walk.Position(now); return Distance(pos.X, pos.Y, to.X, to.Y); }).Key;
        }
        state.Pet = collector;
        state.Item = drop.Id;
        state.Started = state.Seconds;
        if (await CosmeticsFeature.WalkPetTo(player, collector, to, () => Active(player))) return true;
        await Release(player, state);
        return false;
    }

    async Task Tick(Player player, double seconds)
    {
        var state = states.GetValue(player, _ => new());
        await state.Gate.WaitAsync();
        try
        {
            var profile = ProfileOf(player);
            if (!profile.Enabled || !Active(player)) { await Release(player, state); return; }
            state.Seconds += Math.Max(0, seconds);
            foreach (uint old in state.RetryAfter.Where(e => e.Value <= state.Seconds).Select(e => e.Key).ToArray())
                state.RetryAfter.Remove(old);
            var drop = FindTarget(player, state, profile);
            if (drop is null) { await Release(player, state); return; }
            if (drop.Id != state.Item && !await StartWalk(player, state, drop)) return;
            var to = (X: drop.Item.GridX, Y: drop.Item.GridY);
            Game.GroundPickup? pickup = null;
            StashPickup? stashPickup = null;
            lock (player.Pets)
            {
                if (Active(player) && state.Pet is uint id && player.Pets.TryGetValue(id, out var pet) && Visible(player, drop.Id)
                    && ReferenceEquals(player.Instance.Ground.Get(drop.Id), drop.Item))
                {
                    var current = ProfileOf(player);
                    double now = player.Clock.Elapsed.TotalSeconds;
                    var owner = player.Walk.Position(now); var collector = pet.Walk.Position(now);
                    if (Accept(drop, current) && Distance(owner.X, owner.Y, to.X, to.Y) <= Math.Clamp(current.Range, 5, 100))
                    {
                        if (Distance(collector.X, collector.Y, to.X, to.Y) <= 2)
                        {
                            if (current.StoreInStash)
                                stashPickup = TakeToAffinityStash(player, drop.Id, drop.Item);
                            if (stashPickup is null)
                                pickup = Game.TakeGroundStack(player, drop.Id, drop.Item);
                        }
                        else if (state.Seconds - state.Started < 10) return;
                    }
                }
            }
            state.Item = null;
            if (stashPickup is not null)
                await SendStashPickup(player, drop.Id, stashPickup);
            else if (pickup is not null)
                await Game.SendPickup(player, drop.Id, pickup);
            else state.RetryAfter[drop.Id] = state.Seconds + 2;

            // Start the next walk before the following tick can send the collector back to its owner.
            if (Active(player) && FindTarget(player, state, profile) is { } next)
                await StartWalk(player, state, next);
            else
                await Release(player, state);
        }
        finally { state.Gate.Release(); }
    }

    static double Distance(int x, int y, int toX, int toY) => Math.Sqrt(Math.Pow((double)x - toX, 2) + Math.Pow((double)y - toY, 2));

    async Task Command(Player player, string[] args)
    {
        var state = states.GetValue(player, _ => new());
        await state.Gate.WaitAsync();
        try
        {
            if (!mod.Lifetime.IsActive) return;
            var profile = ProfileOf(player);
            string action = args.Length == 0 ? "status" : args[0].ToLowerInvariant();
            if (action is "status" or "list")
            {
                string rules = string.Join(", ", profile.Rules.OrderBy(r => r.Key).Select(r => $"{r.Key}: {(r.Value == 0 ? "blocked" : "min " + r.Value)}"));
                await player.Commands!.Reply($"Pet Loot: {(profile.Enabled ? "on" : "paused")}; gold {profile.Gold}; common currency {profile.CommonCurrency}; all currency {profile.AllCurrency}; cards {profile.DivinationCards}; fragments {profile.MapFragments}; auto-stash {profile.StoreInStash}; range {profile.Range}; pet speed {profile.MovementSpeed.ToString(System.Globalization.CultureInfo.InvariantCulture)}x.\n"
                    + $"Overrides: {(rules.Length == 0 ? "none" : rules)}\n"
                    + "/petloot on|off|toggle; gold|common|stash on|off; range 5-100; speed 0.25-10; allow <item> [minimum]; block|remove <item>; nearby; reset");
                return;
            }
            if (action == "nearby")
            {
                var nearby = Nearby(player, profile).Take(12).ToArray();
                await player.Commands!.Reply(nearby.Length == 0 ? "No nearby items." : string.Join("\n", nearby.Select(i => $"{i.Type.Name} x{i.Item.Item.StackSize}: {i.Type.Id}")));
                return;
            }
            if (action is "on" or "off" or "toggle")
                profile = profile with { Enabled = action == "on" || action == "toggle" && !profile.Enabled };
            else if (action is "gold" or "common" or "stash" && args.Length == 2 && args[1] is "on" or "off")
                profile = action switch
                {
                    "gold" => profile with { Gold = args[1] == "on" },
                    "common" => profile with { CommonCurrency = args[1] == "on" },
                    _ => profile with { StoreInStash = args[1] == "on" },
                };
            else if (action == "range" && args.Length == 2 && int.TryParse(args[1], out int range) && range is >= 5 and <= 100)
                profile = profile with { Range = range };
            else if (action == "speed")
            {
                if (args.Length != 2 || !double.TryParse(args[1], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double speed) || !double.IsFinite(speed) || speed is < .25 or > 10)
                { await player.Commands!.Reply("Use /petloot speed <0.25-10>; 1 is normal, 2 is double speed."); return; }
                profile = profile with { MovementSpeed = speed };
            }
            else if (action is "allow" or "block" or "remove" && args.Length > 1)
            {
                int minimum = 1, end = args.Length;
                if (action == "allow" && args.Length > 2 && int.TryParse(args[^1], out int parsed)) { minimum = parsed; end--; }
                string name = string.Join(" ", args.Skip(1).Take(end - 1)).Trim().Trim('"');
                if (name.Length == 0 || minimum is < 1 or > 65535)
                { await player.Commands!.Reply("Use /petloot allow <item name or metadata> [1-65535]."); return; }
                var rules = new Dictionary<string, int>(profile.Rules, StringComparer.OrdinalIgnoreCase);
                if (action == "remove") rules.Remove(name);
                else rules[name] = action == "block" ? 0 : minimum;
                profile = profile with { Rules = rules };
            }
            else if (action != "reset")
            { await player.Commands!.Reply("Unknown option. /petloot lists commands and current rules."); return; }

            await Release(player, state); // no pending target survives pause or a filter change
            lock (choicesGate)
            {
                var profiles = new Dictionary<string, Profile>(choices.Profiles);
                if (action == "reset") profiles.Remove(Key(player)); else profiles[Key(player)] = profile;
                var next = choices with { Profiles = profiles };
                mod.SaveSettings(next);
                choices = next;
            }
            await player.Commands!.Reply(action == "reset" ? "Pet Loot: this character now uses the server defaults."
                : $"Pet Loot saved for {Program.CharacterName(player)}: {(profile.Enabled ? "on" : "paused")}. /petloot list");
        }
        finally { state.Gate.Release(); }
    }
}
