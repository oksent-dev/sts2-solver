// Targeted native regressions for CombatSolver 0.51.1–0.51.4 reports.
// Reference: Torch1230/CombatSolver bb0544d2, coverage/fixtures and docs/issues/reports-20261113-logic.md
// (MIT, Copyright (c) 2026 Torch1230 and contributors). Uses this repository's packed-state executor.
using System.Globalization;
using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using Sts2Solver.Import;
using Sts2Solver.Ai.Combat;
using Sts2Solver.Ai.Combat.Policy;
using Sts2Solver.Autoplay;
using Sts2Solver.Simulation.Combat;
using Sts2Solver.TestHost;
using NativePlayer = MegaCrit.Sts2.Core.Entities.Players.Player;

namespace Differential;

internal static class NativeEffectChecks
{
    internal static int Run(string path, string[] commands)
    {
        MainLoopContext loop = new();
        SynchronizationContext.SetSynchronizationContext(loop);
        GameBootstrap.ApplyGodotBypasses();
        GameBootstrap.SkipGodotNodeStaticConstructors();
        GameBootstrap.InitializeStaticState();
        TerminalBattleCapture.Install();
        OfflineRequest request = JsonSerializer.Deserialize<OfflineRequest>(
            File.ReadAllText(path), OfflineJson.Options)!;
        Task<CombatState> build = ScenarioBuilder.BuildAsync(new OfflineCombatWaiter(loop), request,
            turnSetupSelector: new TurnSetupCardSelector(0));
        loop.RunUntilCompleted(build, TimeSpan.FromSeconds(120), "native effect root");
        CombatState state = build.GetAwaiter().GetResult();
        NativePlayer player = LocalContext.GetMe(state)!;
        Rules rules = RulesCompiler.Compile(state, player, (RunState)state.RunState);
        LiveCombatTracker tracker = new(state);
        Battle current = tracker.ImportRoot(state, player, rules);
        tracker.Observe(current);
        Console.WriteLine($"NATIVE_EFFECT_ROOT scenario={request.ScenarioId} potion_slots={current.PotionSlotCount}");
        SearchCase? initialGoldRequest = null;
        SearchCase? potionLedgerRequest = null;
        foreach (string command in commands)
        {
            string[] fields = command.Split(':');
            if (fields is ["random", var seed, var steps])
            {
                Random random = new(int.Parse(seed, CultureInfo.InvariantCulture));
                int limit = int.Parse(steps, CultureInfo.InvariantCulture);
                if (limit <= 0) throw new InvalidDataException("Random walk must have positive steps.");
                CombatActionCoverage coverage = new();
                int executed = 0;
                while (executed < limit && current.Outcome == Outcome.None)
                {
                    ReplayedAction planned;
                    try
                    {
                        planned = RandomCombatPolicy.Choose(current, rules, random, coverage)
                            ?? throw new InvalidDataException("Ongoing battle has no legal action.");
                    }
                    catch (CapacityException exception)
                    {
                        // This action cannot be represented; retain the verified prefix and report the limit.
                        Console.WriteLine($"NATIVE_WALK_LIMIT step={executed} reason={exception.Message}");
                        break;
                    }
                    Console.WriteLine($"NATIVE_WALK_ACTION step={executed} action={CombatPilotAction.Describe(planned)} selections={string.Join(",", planned.Choices.Select(c => c.Selection.ToString("X", CultureInfo.InvariantCulture)))}");
                    Execute(planned);
                    coverage.CountAction(planned.Action.Kind);
                    if (planned.Action.Kind == PlayerActionKind.PlayCard)
                        coverage.CountCard(Registry.Card(planned.Before.Cards[planned.Action.HandIndex].Id).NativeId);
                    executed++;
                }
                foreach (var entry in coverage.Cards)
                    Console.WriteLine($"NATIVE_WALK_CARD {entry.Key}={entry.Count}");
                Console.WriteLine($"NATIVE_WALK_OK scenario={request.ScenarioId} seed={seed} actions={executed} outcome={current.Outcome}");
            }
            else if (fields is [("generate" or "replace" or "transform"), var cardId])
            {
                CheckArrowEntry(loop, state, player, rules, current, fields[0], cardId);
                rules = RulesCompiler.Compile(state, player, (RunState)state.RunState);
                tracker = new(state);
                current = tracker.ImportRoot(state, player, rules);
                tracker.Observe(current);
            }
            else if (fields is ["hp-loss-clamp"])
            {
                foreach (decimal amount in new[] { decimal.MinValue, -3.25m, -1m, -0.25m, 0m, 1.75m, 75m, decimal.MaxValue })
                {
                    var native = new MegaCrit.Sts2.Core.Entities.Creatures.Creature(player, 75, 100);
                    Creature simulated = new() { CurrentHp = 75, MaxHp = 100 };
                    var expected = native.LoseHpInternal(amount);
                    var actual = Kernel.LoseHp(ref simulated, Limits.PlayerOwner, amount, ValueProps.Move);
                    if (simulated.CurrentHp != native.CurrentHp || actual.WasTargetKilled != expected.killed
                        || actual.UnblockedDamage != expected.hpLost || actual.OverkillDamage != expected.overkillAmount)
                        throw new InvalidDataException($"HP loss {amount}: native={native.CurrentHp}, solver={simulated.CurrentHp}.");
                }
            }
            else if (fields is ["gremlin-gold", var percent])
            {
                var fresh = Compile();
                initialGoldRequest ??= fresh;
                int nativePercent = (int)(100 * state.Encounter!.CalculateGoldProportion(state));
                bool lost = nativePercent < 100 && rules.Mode != CombatMode.Blitz;
                if (nativePercent != int.Parse(percent, CultureInfo.InvariantCulture)
                    || fresh.Options.Scorer!.Features(current, 0).LosesEncounterGold != lost
                    || initialGoldRequest.Options.Scorer!.Features(current, 0).LosesEncounterGold != lost)
                    throw new InvalidDataException($"Gremlin encounter gold: native={nativePercent}%, expected={percent}%.");
            }
            else if (fields is ["bottle", var slotText, var expectedPotion])
            {
                int slot = int.Parse(slotText, CultureInfo.InvariantCulture);
                string? observed = player.GetPotionAtSlotIndex(slot)?.Id.Entry;
                if (observed != expectedPotion)
                    throw new InvalidDataException($"Slot {slot}: expected {expectedPotion}, got {observed}.");
            }
            else if (fields is ["potion-ledger", var count, var price])
            {
                potionLedgerRequest ??= Compile();
                var usage = potionLedgerRequest.Options.Scorer!.MeasurePotions(current);
                if (usage.UseCount != int.Parse(count, CultureInfo.InvariantCulture)
                    || usage.ExplicitStrategicCost != int.Parse(price, CultureInfo.InvariantCulture))
                    throw new InvalidDataException($"Potion ledger: {usage}.");
            }
            else if (fields is ["potion-win", var bottles])
            {
                var search = Compile();
                var options = SearchBudgetPolicy.ApplyRegression(search.Options) with { MaxTurns = 1, SearchThreads = 1 };
                var noPotions = options with { Potions = options.Potions with { ForceAllDisabled = true } };
                if (new BeamSolver(rules, noPotions).Solve([current], CancellationToken.None).BestIsVictory)
                    throw new InvalidDataException("Fixture can win the opening turn without a potion.");
                BeamResult result = new BeamSolver(rules, options).Solve([current], CancellationToken.None);
                if (!result.BestIsVictory) throw new InvalidDataException("No opening-turn potion victory.");
                var replay = ReplayedRoute.Build(current, rules, result.BestRoute, true);
                List<string> used = [];
                foreach (var step in replay.Actions)
                {
                    if (step.Action.Kind == PlayerActionKind.UsePotion)
                        used.Add(Registry.Potion((ushort)(step.Before.Potions[step.Action.PotionSlot] - 1)).NativeId);
                    Execute(step);
                }
                string names = string.Join(",", used);
                if (names != bottles)
                    throw new InvalidDataException($"Winning potions: {names}, expected {bottles}.");
            }
            else if (fields is ["potion-hp-choice", var savedHp])
            {
                SearchCase search = Compile();
                SearchPlan plan = PotionChoicePlan();
                CombatSearchResult result = Solve(search, plan);
                if (result.Beam is not { BestIsVictory: true } baseline
                    || baseline.BestRoute.Any(action => action.Kind == PlayerActionKind.UsePotion)
                    || result.PotionAlternative is not { } alternative)
                {
                    throw new InvalidDataException("Expected two victories and the smart potion-free route.");
                }
                var normal = ReplayedRoute.Build(current, rules, baseline.BestRoute, true);
                if (normal.Actions[^1].After.Counter(Counter.CumulativeHpLost)
                    - alternative.Quality.HpLost != int.Parse(savedHp, CultureInfo.InvariantCulture))
                    throw new InvalidDataException("Unexpected HP savings for the potion alternative.");
                CombatSearchResult protectedResult = Solve(search with
                {
                    Options = search.Options with
                    {
                        Potions = new(new(PotionUseMode.Smart,
                            [new(0, "FIRE_POTION", PotionDirective.Disabled)]), false),
                    },
                }, plan);
                if (protectedResult.PotionAlternative != null || protectedResult.Beam is not { BestIsVictory: true })
                    throw new InvalidDataException("Protected bottle was offered or the baseline was lost.");
                var replay = ReplayedRoute.Build(current, rules, alternative.Actions, true);
                foreach (var step in replay.Actions)
                    Execute(step);
            }
            else if (fields is ["potion-theft-choice", var policyName, var normalLoss, var potionLoss, var escapes])
            {
                SearchTheftPolicy policy = Enum.Parse<SearchTheftPolicy>(policyName);
                SearchCase search = Compile(Policy() with { TheftPolicy = policy });
                if (search.Options.Scorer!.RulesForCodec.PreferCapturingThieves
                    != (policy == SearchTheftPolicy.PreserveResources))
                    throw new InvalidDataException("Theft capture policy did not survive the request round trip.");
                CombatSearchResult result = Solve(search, PotionChoicePlan());
                if (result.Beam is not { BestIsVictory: true } baseline
                    || baseline.BestRoute.Any(action => action.Kind == PlayerActionKind.UsePotion)
                    || result.PotionAlternative is not { } alternative)
                {
                    throw new InvalidDataException("Expected two victories and the smart potion-free route.");
                }
                var normal = ReplayedRoute.Build(current, rules, baseline.BestRoute, true);
                var replay = ReplayedRoute.Build(current, rules, alternative.Actions, true);
                bool escaped = bool.Parse(escapes);
                int baselineDamage = normal.Actions[^1].After.Counter(Counter.CumulativeHpLost);
                int potionDamage = replay.Actions[^1].After.Counter(Counter.CumulativeHpLost);
                int baselineEscapes = TheftEncounterStrategy.CountEscapes(normal.Actions[^1].After);
                int potionEscapes = TheftEncounterStrategy.CountEscapes(replay.Actions[^1].After);
                if (baselineDamage != int.Parse(normalLoss, CultureInfo.InvariantCulture)
                    || potionDamage != int.Parse(potionLoss, CultureInfo.InvariantCulture)
                    || potionDamage != alternative.Quality.HpLost
                    || (baselineEscapes > 0) != escaped
                    || (potionEscapes > 0) != escaped)
                {
                    throw new InvalidDataException(
                        $"Theft potion choice: base={baselineDamage}/{baselineEscapes}, potion={potionDamage}/{potionEscapes}.");
                }
                // Fixtures with an owned card in the draw pile exercise a real theft and return.
                if (request.Cards.Any(card => card.TreatAsDeckCard)
                    && (!replay.Actions.Any(step => step.After.Counter(Counter.OutstandingStolenCards) > 0)
                        || replay.Actions[^1].After.Counter(Counter.OutstandingStolenCards) != 0))
                {
                    throw new InvalidDataException("The potion capture did not recover the stolen deck card.");
                }
                foreach (var step in replay.Actions)
                    Execute(step);
            }
            else if (fields is ["boss-growth-priority", _] or ["boss-growth-priority", _, _])
            {
                bool prioritized = bool.Parse(fields[1]);
                SearchPolicy policy = Policy() with { GrowthBudgets = default };
                SearchCase search = Compile(policy);
                if (search.Options.Scorer!.RulesForCodec.PrioritizeGrowthOnVictory != prioritized
                    || Compile(policy with { IgnoreGrowthRewards = true })
                        .Options.Scorer!.RulesForCodec.PrioritizeGrowthOnVictory)
                {
                    throw new InvalidDataException($"Unexpected growth override in act {state.RunState.CurrentActIndex + 1}.");
                }
                // Some Dread modifiers change which card can win this constructed fight.
                // "policy-only" verifies the compiled scope without assuming an unmodified duel.
                if (fields.Length == 3 && fields[2] == "policy-only")
                {
                    Console.WriteLine($"NATIVE_EFFECT_OK scenario={request.ScenarioId} command={command}");
                    continue;
                }
                bool feedWins = fields.Length == 3 ? bool.Parse(fields[2]) : prioritized;
                var options = SearchBudgetPolicy.ApplyRegression(search.Options) with
                {
                    BeamWidth = 24,
                    MaxExpandedNodes = 1024,
                    MaxTurns = 2,
                    SearchThreads = 1,
                };
                BeamResult beam = new BeamSolver(rules, options).Solve([current], CancellationToken.None);
                var replay = ReplayedRoute.Build(current, rules, beam.BestRoute, true);
                Battle end = replay.Actions[^1].After;
                int feed = GrowthRewards.Get(end, GrowthRewardSource.Feed);
                int damage = end.Counter(Counter.CumulativeHpLost);
                if (feed != (feedWins ? 1 : 0) || (damage > 0) != feedWins)
                    throw new InvalidDataException($"Unexpected growth plan: Feed={feed}, damage={damage}.");
                foreach (var step in replay.Actions)
                    Execute(step);
            }
            else if (fields is ["growth-target", var targetSource, var targetCount])
            {
                var source = Enum.Parse<GrowthSource>(targetSource);
                SearchPolicy policy = Policy();
                var score = Compile().Options.Scorer!.RulesForCodec;
                int required = score.RequiredGrowthRewards.Get(source);
                if (required != int.Parse(targetCount, CultureInfo.InvariantCulture)
                    || score.GrowthBudgets != policy.EffectiveGrowthBudgets.ToCore())
                    throw new InvalidDataException($"Growth target {source}={required}, budgets={score.GrowthBudgets}.");
            }
            else if (fields is ["growth-reward", var rewardSource, var rewardCount])
            {
                int actual = GrowthRewards.Get(current, Enum.Parse<GrowthRewardSource>(rewardSource));
                if (actual != int.Parse(rewardCount, CultureInfo.InvariantCulture))
                    throw new InvalidDataException($"Growth reward {rewardSource}={actual}, expected {rewardCount}.");
            }
            else if (fields is ["daily", var modifier])
            {
                Rules afterPrefix = RulesCompiler.CompileAfterPrefix(state, player, (RunState)state.RunState, current);
                Rules decoded = RulesCodec.Decode(RulesCodec.Encode(afterPrefix));
                if (rules.Mode != CombatMode.Daily || afterPrefix.Mode != rules.Mode || decoded.Mode != rules.Mode
                    || !state.Modifiers.Any(m => m.Id.Entry == modifier)
                    || afterPrefix.Environment != rules.Environment || decoded.Environment != rules.Environment)
                    throw new InvalidDataException($"Daily rules differ at capture, prefix or decode: {modifier}.");
            }
            else if (fields is ["generation-closure"])
            {
                CheckGenerationClosure(rules, current);
                CheckGenerationClosure(
                    RulesCompiler.CompileAfterPrefix(state, player, (RunState)state.RunState, current), current);
            }
            else if (fields is ["outstanding-gold", var expected])
            {
                int actual = current.Counter(Counter.OutstandingStolenGold);
                if (actual != int.Parse(expected, CultureInfo.InvariantCulture))
                    throw new InvalidDataException($"Outstanding stolen gold {actual}, expected {expected}.");
            }
            else if (fields is ["recapture"])
            {
                rules = RulesCompiler.Compile(state, player, (RunState)state.RunState);
                tracker = new(state);
                current = tracker.ImportRoot(state, player, rules);
                tracker.Observe(current);
            }
            else
            {
                PlayerAction action = fields[0] switch
                {
                    "end" => PlayerAction.EndTurn(),
                    "potion" when fields.Length >= 3 =>
                        PlayerAction.UsePotion(int.Parse(fields[1]), byte.Parse(fields[2])),
                    "play" when fields.Length >= 3 =>
                        PlayerAction.PlayCard(int.Parse(fields[1]), byte.Parse(fields[2])),
                    _ => throw new InvalidDataException($"Unknown effect command: {command}"),
                };
                for (int index = fields[0] == "end" ? 1 : 3; index < fields.Length; index++)
                {
                    if (!fields[index].Contains(','))
                    {
                        action = action.WithChoice(ulong.Parse(fields[index], CultureInfo.InvariantCulture));
                        continue;
                    }
                    Battle partial = current;
                    int[] order = fields[index].Split(',').Select(int.Parse).ToArray();
                    if (Kernel.Step(ref partial, action, rules, out ChoiceRequest choice) != StepResult.NeedsChoice
                        || !choice.OrderMatters || !OrderedCardChoice.TryEncode(choice, order, out ulong rank))
                        throw new InvalidDataException("Action has no matching ordered choice: " + command);
                    action = action.WithChoice(rank, ordered: true);
                }
                Battle after = current;
                if (Kernel.Step(ref after, action, rules, out _) != StepResult.Completed)
                    throw new InvalidDataException("Effect command needs more choices: " + command);
                ReplayedAction planned = ReplayedRoute.Build(current, rules, [action],
                    after.Outcome == Outcome.Victory).Actions[0];
                Execute(planned);
            }
            Console.WriteLine($"NATIVE_EFFECT_OK scenario={request.ScenarioId} command={command} arrows={current.Fool.ArrowCount}");
        }
        return 0;

        SearchPolicy Policy() => SearchPolicyOverrides.ApplyOverrides(SearchPolicyCapture.Capture(state, player), request, player);

        static SearchPlan PotionChoicePlan() => new(12, 8, 16, 12, 256 * 1024 * 1024)
        {
            MillisecondsPerWidth = 100,
            NodesPerWidth = 16_000,
            OfferPotionAlternative = true,
        };

        static CombatSearchResult Solve(SearchCase search, SearchPlan plan)
            => CombatSearchCoordinator.RunAsync(new(search, plan), new(), (member, storage, token) =>
            {
                BeamResult beam = new BeamSolver(member.Rules, member.Options).Solve(member.Battles, storage, token);
                return ValueTask.FromResult(new SearchMemberMeasurement(beam, "ok", null,
                    (long)beam.Elapsed.TotalMilliseconds));
            }, CancellationToken.None).GetAwaiter().GetResult();

        SearchCase Compile(SearchPolicy? policy = null)
        {
            var search = SearchRequestCompiler.CompileRequest(state, player, rules, current, policy ?? Policy(),
                EvaluationRootFacts.Default, SearchPerformanceProfile.For(SearchPerformanceTier.Medium),
                deterministic: true, searchMemoryBudgetBytes: 256 * 1024 * 1024);
            return SearchCodec.DecodeRequest(SearchCodec.EncodeRequest(search));
        }

        void Execute(ReplayedAction planned)
        {
            Battle actual = new NativeActionExecutor(loop, state, player, rules, tracker).Execute(planned);
            string? difference = planned.After.Outcome != Outcome.None
                ? TerminalBattleCapture.Compare(planned.After, rules)
                : CombatRouteDecision.ActionMatches(planned, actual) ? null
                    : string.Join("\n", CombatRouteDecision.BoundaryDiff(planned.After, actual));
            if (difference != null)
            {
                if (Environment.GetEnvironmentVariable("STS2_SOLVER_NATIVE_EVIDENCE") is { Length: > 0 } evidence)
                {
                    string directory = Path.Combine(evidence, request.ScenarioId);
                    Directory.CreateDirectory(directory);
                    File.WriteAllLines(Path.Combine(directory, "before.txt"), BattleDump.Lines(planned.Before));
                    File.WriteAllLines(Path.Combine(directory, "predicted.txt"), BattleDump.Lines(planned.After));
                    File.WriteAllLines(Path.Combine(directory, "actual.txt"), BattleDump.Lines(actual));
                    File.WriteAllBytes(Path.Combine(directory, "before.batl"), BattleCodec.Encode(planned.Before, rules.Relics));
                    File.WriteAllBytes(Path.Combine(directory, "rules.rule"), RulesCodec.Encode(rules));
                }
                throw new InvalidDataException(CombatPilotAction.Describe(planned) + ": " + difference);
            }
            current = planned.After;
            tracker.Observe(current);
        }
    }

    private static void CheckGenerationClosure(Rules rules, in Battle root)
    {
        HashSet<ContentDef> visited = [];
        void Check(ContentDef source)
        {
            if (!visited.Add(source))
                return;
            foreach (var (card, upgrade) in source.GeneratedCards)
            {
                if (!Registry.TryCard(card, out ushort id))
                    throw new InvalidDataException(card);
                _ = rules.Card(id, upgrade);
                Check(Registry.Card(id));
            }
            foreach (string key in source.GeneratedCardPools)
            {
                foreach (ushort id in rules.CardPool(key).Cards)
                {
                    _ = rules.Card(id, 0);
                    Check(Registry.Card(id));
                }
            }
            foreach (string power in source.AppliedPowers)
            {
                if (!Registry.TryPower(power, out ushort id))
                    throw new InvalidDataException(power);
                Check(Registry.Power(id));
            }
        }
        for (int i = 0; i < root.CardCount; i++)
            Check(Registry.Card(root.Cards[i].Id));
        for (int i = 0; i < root.PotionSlotCount; i++)
            if (root.Potions[i] != 0)
                Check(Registry.Potion((ushort)(root.Potions[i] - 1)));
    }

    private static void CheckArrowEntry(MainLoopContext loop, CombatState state, NativePlayer player,
        Rules originalRules, Battle before, string kind, string cardId)
    {
        CardModel native = state.CreateCard(
            NativeLookup.ResolveUnique(ModelDb.AllCards, cardId, "card"), player);
        Task add = kind == "generate"
            ? CardPileCmd.AddGeneratedCardToCombat(native, PileType.Hand, player)
            : CardCmd.Transform(player.PlayerCombatState!.Hand.Cards[0], native);
        loop.RunUntilCompleted(add, TimeSpan.FromSeconds(10), "enter shoot card");
        add.GetAwaiter().GetResult();
        Rules rules = RulesCompiler.Compile(state, player, (RunState)state.RunState);
        if (!originalRules.Relics.Equivalent(rules.Relics))
            throw new InvalidDataException("generation changed the immutable relic roster");
        if (!Registry.TryCard(cardId, out ushort id))
            throw new InvalidDataException($"Unregistered card: {cardId}");
        Card card = Kernel.CreateCard(rules, id);
        Battle simulated = before;
        Exec x = new(ref simulated, rules, PlayerAction.EndTurn());
        switch (kind)
        {
            case "generate":
                if (!Kernel.AddGeneratedCard(ref x, card, Pile.Hand))
                    throw new InvalidDataException("kernel generation rejected");
                break;
            case "replace": Kernel.ReplaceCard(ref x, Pile.Hand, 0, card); break;
            case "transform": Kernel.TransformCards(ref x, Pile.Hand, [0], card, 0); break;
        }
        if (x.NeedsChoice)
            throw new InvalidDataException("card entry unexpectedly requested a choice");
        int expected = player.PlayerCombatState!.Arrows.Count;
        if (simulated.Fool.ArrowCount != expected)
            throw new InvalidDataException($"generated arrow count: native={expected} kernel={simulated.Fool.ArrowCount}");
        for (int i = 0; i < expected; i++)
        {
            var arrow = player.PlayerCombatState.Arrows[i];
            byte flags = (byte)arrow.Status;
            if (simulated.Fool.Arrows[i].Flags != flags)
                throw new InvalidDataException($"arrow {i}: native flags={flags}, kernel={simulated.Fool.Arrows[i].Flags}");
        }
        if (before.Fool.ArrowCount == 0 && simulated.Fool.ArrowCount != 1)
            throw new InvalidDataException("first Shoot card must add one arrow slot");
        if (before.Fool.ArrowCount > 0 && simulated.Fool.ArrowCount != before.Fool.ArrowCount)
            throw new InvalidDataException("existing arrow slots must be preserved");
    }
}
