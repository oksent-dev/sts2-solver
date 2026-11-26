// 对照游戏 0.113.0 (16ac0fe3) 与 0.114.0 (a7b9a9c0) 的同名 CardModel。
using Sts2Solver.Simulation.Combat;
using Sts2Solver.Content.Powers;
namespace Sts2Solver.Content.Cards.Fool;

[ContentId("BLOSSOM_SHOT")]
public sealed class BlossomShot : SingleArrowCard
{
    public override IReadOnlyList<string> AppliedPowers => ["IMPALED_POWER", "STRETCH_POWER"];
    public override void OnPlay(ref Exec x)
    {
        byte target = x.Target;
        if (x.B.Creature(target).IsDead) return;
        int arrow = Kernel.TryShootArrow(ref x);
        if (arrow < 0 || x.NeedsChoice || x.B.Creature(target).IsDead) return;
        int outer = x.B.Fool.ActiveAttack;
        x.B.Fool.ActiveAttack = ++x.B.Fool.AttackSerial;
        try
        {
            Kernel.CardAttack(ref x, FoolEffects.Var(ref x, 0), 1, AttackTargeting.Single, target,
                ValueProps.Move | ValueProps.FromArrow, endAttack: false);
            if (x.NeedsChoice) return;
            int amount = x.LastDamageTotal + x.LastDamageOverkill;
            Kernel.EndAttackContext(ref x, Limits.PlayerOwner);
            if (!x.NeedsChoice) FoolEffects.Apply<StretchPower>(ref x, amount);
        }
        finally { x.B.Fool.ActiveAttack = outer; }
        if (!x.NeedsChoice) Kernel.ImpaleArrow(ref x, target, arrow);
    }
}

[ContentId("RAIN_SHOT")]
public sealed class RainShot : SingleArrowCard
{
    public override void OnPlay(ref Exec x)
    {
        byte target = x.Target;
        if (x.B.Creature(target).IsDead) return;
        int arrow = Kernel.TryShootArrow(ref x);
        if (arrow < 0 || x.NeedsChoice) return;
        // The enclosing AttackContext has Move props. Only the first damage call is FromArrow.
        x.AttackUnblockedHits = 0;
        BeforeAttackHook before = new() { Attacker = Limits.PlayerOwner, Props = ValueProps.Move };
        HookDispatch.Dispatch(ref x, ref before, gatedByEnding: true);
        if (x.NeedsChoice) return;
        Kernel.BeginAttack(ref x, ValueProps.Move, hasCardSource: true);
        Span<byte> targets = stackalloc byte[Limits.Enemies];
        targets[0] = target;
        Kernel.Damage(ref x, targets[..1], FoolEffects.Var(ref x, 0),
            ValueProps.Move | ValueProps.FromArrow, Limits.PlayerOwner, true, x.Card);
        if (x.NeedsChoice) return;
        int amount = x.LastDamageTotal + x.LastDamageOverkill;
        Kernel.SetPowerAmount(ref x.B, Limits.PlayerOwner, Registry.PowerId<AimPower>(), 0);
        Kernel.SetPowerAmount(ref x.B, Limits.PlayerOwner, Registry.PowerId<QuietusPower>(), 0);
        int count = 0;
        for (int i = 0; i < x.B.RosterCount; i++)
        {
            byte owner = Kernel.EnemyOwner(x.B.Roster[i]);
            if (owner != target && Kernel.IsHittable(x.B, owner)) targets[count++] = owner;
        }
        if (count > 0) Kernel.Damage(ref x, targets[..count], amount, ValueProps.Move,
            Limits.PlayerOwner, true, x.Card, capOnly: true);
        if (x.NeedsChoice) return;
        Kernel.ImpaleArrow(ref x, target, arrow);
        if (!x.NeedsChoice) Kernel.EndAttackContext(ref x, Limits.PlayerOwner);
    }
}

[ContentId("THE_SHOT")]
public sealed class TheShot : SingleArrowCard
{
    public override IReadOnlyList<string> VarNames => ["CalculationBase", "ExtraDamage"];
    public override IReadOnlyList<string> VarNames114 => ["Damage"];
    public override bool TryGetCalculatedDamage(ref Exec x, in Card self, byte target,
        bool selfInHand, out decimal damage)
    {
        damage = CardEffects.Var(x.B, x.R, self, 0);
        if (!x.R.Uses114Rules) damage += CardEffects.Var(x.B, x.R, self, 1) * self.Private;
        return true;
    }
    public override void OnPlay(ref Exec x)
    {
        TryGetCalculatedDamage(ref x, x.Card, x.Target, false, out decimal damage);
        Kernel.ShootArrow(ref x, damage);
    }
}

[ContentId("FLORESCENCE")]
public sealed class Florescence : CardDef
{
    public override IReadOnlyList<(string CardId, int Upgrade)> GeneratedCards => [("THE_SHOT", 0), ("THE_SHOT", 1)];
    public override void OnPlay(ref Exec x)
    {
        if (x.R.Uses114Rules)
        {
            Span<int> options = stackalloc int[x.B.HandCount];
            for (int i = 0; i < options.Length; i++) options[i] = i;
            Span<int> selected = stackalloc int[1];
            if (Kernel.ChooseCards(ref x, ChoiceEffect.Transform, Pile.Hand, options, 1, selected, out int chosen)
                && chosen > 0)
            {
                Card replacement = Kernel.CreateCard(x.R, Registry.CardId<TheShot>(), x.Card.Upgrade);
                Kernel.ReplaceCard(ref x, Pile.Hand, selected[0], replacement);
            }
            return;
        }

        int count = 0;
        for (int i = 0; i < x.B.CardCount; i++)
            if (Piles.PileOf(x.B, i, out _) != Pile.Exhaust
                && (x.R.Card(x.B.Cards[i].Id, x.B.Cards[i].Upgrade).Tags & CardTag.Shoot) != 0) count++;
        Span<byte> marks = stackalloc byte[count];
        Span<byte> outer = stackalloc byte[count];
        int saved = Kernel.ReserveTransientMarks(ref x, count, out int first);
        int next = 0;
        for (int i = 0; i < x.B.CardCount; i++)
        {
            if (Piles.PileOf(x.B, i, out _) == Pile.Exhaust
                || (x.R.Card(x.B.Cards[i].Id, x.B.Cards[i].Upgrade).Tags & CardTag.Shoot) == 0) continue;
            outer[next] = x.B.Cards[i].TransientMark;
            marks[next] = checked((byte)(first + next));
            x.B.Cards[i].TransientMark = marks[next++];
        }
        try
        {
            for (int i = 0; i < count; i++)
            {
                if (Kernel.TryFindUniqueTransientMark(x.B, marks[i], out Pile pile, out int index))
                {
                    int playCount = x.B.PlayCount;
                    Kernel.Exhaust(ref x, pile, index);
                    // Exhausting an earlier queued arrow shifts this auto-play's own slot.
                    if (pile == Pile.Play && index < x.PlayPosition && x.B.PlayCount < playCount)
                        x.PlayPosition--;
                }
                if (x.NeedsChoice) return;
            }
        }
        finally
        {
            Kernel.RestoreMarkedCards(ref x.B, marks, outer);
            Kernel.ReleaseTransientMarks(ref x, saved, first, count);
        }
        Card shot = Kernel.CreateCard(x.R, Registry.CardId<TheShot>(), x.Card.Upgrade);
        shot.Private = checked((short)count);
        Kernel.AddGeneratedCard(ref x, shot, Pile.Hand);
    }
}
