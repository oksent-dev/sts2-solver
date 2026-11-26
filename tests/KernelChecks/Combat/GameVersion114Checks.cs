using Sts2Solver.Content.Cards.Fool;
using Sts2Solver.Content.Powers;
using Sts2Solver.Simulation.Combat;

namespace Sts2Solver.KernelChecks;

internal static class GameVersion114Checks
{
    internal static void Run()
    {
        ushort arrowStab = Registry.CardId<ArrowStab>();
        ushort growth = Registry.CardId<Growth>();
        ushort optimism = Registry.CardId<Optimism>();
        ushort sadness = Registry.CardId<Sadness>();
        ushort defend = Registry.CardId<DefendFool>();
        ushort choLimbs = Registry.CardId<ChoLimbs>();
        RulesDraft draft = new() { Uses114Rules = true, BaseMaxEnergy = 3, RootEnemyCount = 1 };
        draft.SetCard(arrowStab, 0, Stats(CardType.Attack, TargetType.AnyEnemy, [13m, 6m]));
        draft.SetCard(growth, 0, Stats(CardType.Skill, TargetType.Self, [8m], block: true));
        draft.SetCard(optimism, 0, Stats(CardType.Skill, TargetType.Self, [], keywords: Keywords.Exhaust));
        draft.SetCard(sadness, 0, Stats(CardType.Status, TargetType.None, [], keywords: Keywords.Unplayable));
        draft.SetCard(defend, 0, Stats(CardType.Skill, TargetType.Self, [4m], block: true));
        draft.SetCard(choLimbs, 0, Stats(CardType.Skill, TargetType.Self, [4m], block: true));
        Rules rules = RulesCodec.Decode(RulesCodec.Encode(draft.Build()));

        Battle attack = Start();
        byte enemy = Kernel.EnemyOwner(0);
        attack.Enemies[0].Creature.Block = 10;
        attack.Powers[0] = new Power { Owner = enemy, Id = Registry.PowerId<HardToKillPower>(), Amount = 9 };
        attack.PowerCount = 1;
        Add(ref attack, rules, Pile.Hand, arrowStab);
        Kernel.Step(ref attack, PlayerAction.PlayCard(0, enemy), rules, out _);
        Assert(attack.Enemies[0].Creature.CurrentHp == 97 && attack.Enemies[0].Creature.Block == 0,
            "Hard to Kill must cap the HP loss left after block");
        Assert(Kernel.GetAmount(attack, Limits.PlayerOwner, Registry.PowerId<AimPower>()) == 6,
            "Arrow Stab must grant Aim after dealing damage");

        Battle hand = Start();
        Add(ref hand, rules, Pile.Hand, growth, sadness, sadness, optimism);
        Add(ref hand, rules, Pile.Draw, defend);
        Kernel.Step(ref hand, PlayerAction.PlayCard(0, Limits.NoOwner), rules, out _);
        Assert(hand.Player.Block == 8 && hand.HandCount == 3
            && Piles.ReadCards(hand, Pile.Hand).ToArray().Count(card => card.Id == growth && card.IsClone) == 1,
            "Growth must gain block and transform one Sadness into a clone");
        Kernel.Step(ref hand, PlayerAction.PlayCard(2, Limits.NoOwner), rules, out _);
        Assert(hand.ExhaustCount == 2 && hand.HandCount == 2 && hand.DrawCount == 0,
            "Optimism must exhaust the remaining Sadness and draw one card");

        Battle block = Start();
        block.Powers[0] = new Power
        {
            Owner = Limits.PlayerOwner,
            Id = Registry.PowerId<UnmovablePower>(),
            Amount = 2,
        };
        block.PowerCount = 1;
        Add(ref block, rules, Pile.Hand, choLimbs, defend, defend);
        Kernel.Step(ref block, PlayerAction.PlayCard(0, Limits.NoOwner), rules, out _);
        Assert(block.Player.Block == 16 && block.Counter(Counter.BlockCardsPlayedThisTurn) == 1,
            "multiple block gains in one play must use one Unmovable slot");
        Kernel.Step(ref block, PlayerAction.PlayCard(0, Limits.NoOwner), rules, out _);
        Kernel.Step(ref block, PlayerAction.PlayCard(0, Limits.NoOwner), rules, out _);
        Assert(block.Player.Block == 28 && block.Counter(Counter.BlockCardsPlayedThisTurn) == 3,
            "Unmovable must double exactly the first two distinct block plays");
        Console.WriteLine("GAME_VERSION_114 hard-to-kill/arrow-stab/growth/optimism/unmovable=pass");
    }

    private static CardStats Stats(CardType type, TargetType target, decimal[] vars, bool block = false,
        Keywords keywords = Keywords.None)
        => new()
        {
            Type = type,
            Target = target,
            Rarity = CardRarity.Common,
            EnergyCost = 1,
            CostsX = false,
            StarCost = -1,
            StarCostsX = false,
            MaxUpgradeLevel = 0,
            GainsBlock = block,
            Keywords = keywords,
            Vars = vars,
        };

    private static Battle Start()
    {
        Battle battle = default;
        battle.Round = 1;
        battle.PlayerTurn = 1;
        battle.Side = Side.Player;
        battle.Phase = PlayerPhase.Play;
        battle.Flags = BattleFlags.PlayerHooksActive;
        battle.Energy = 4;
        battle.MaxHandSize = 10;
        battle.Player = new Creature { CurrentHp = 50, MaxHp = 50, Flags = CreatureFlags.Present };
        battle.EnemyCount = 1;
        battle.RosterCount = 1;
        battle.Roster[0] = 0;
        battle.Enemies[0].Flags = EnemyFlags.InCombat;
        battle.Enemies[0].Creature = new Creature { CurrentHp = 100, MaxHp = 100, Flags = CreatureFlags.Present };
        battle.RngStream(RngStream.CombatCardSelection) = RngState.FromSeed(114);
        return battle;
    }

    private static void Add(ref Battle battle, Rules rules, Pile pile, params ushort[] cards)
    {
        foreach (ushort card in cards)
            Piles.Append(ref battle, pile, Kernel.CreateCard(rules, card));
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidDataException(message);
    }
}
