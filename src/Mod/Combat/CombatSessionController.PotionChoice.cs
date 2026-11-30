using Sts2Solver.Ai.Combat.Policy;
using Sts2Solver.Import;
using Sts2Solver.Simulation.Combat;

namespace Sts2Solver;

internal static partial class CombatSessionController
{
    private const string PotionChoicePause = "potion_choice";

    private static CombatControllerResult? AvailablePotionChoice(bool currentRouteMatches)
    {
        if (_search != null || HasBlockingDeployment || _runCombat
            || _latestResult is not { PotionAlternative: { } alternative } result
            || result.StartTurn != CurrentTurn() || !CanRunCombat()
            || !PotionAlternativeAllowed(alternative))
        {
            return null;
        }
        if (PlayerTurnSetupRuntime.HasActivePage)
            return !PlayerTurnSetupRuntime.IsDriving && ReferenceEquals(_turnSetupResult, result)
                ? result : null;
        return currentRouteMatches && (!ReferenceEquals(_routeSource, result) || _routeIndex == 0)
            ? result : null;
    }

    private static bool TryPauseForPotionChoice(CombatControllerResult result)
    {
        if (result.PotionAlternative is not { } alternative || !PotionAlternativeAllowed(alternative)
            || result.StartTurn != CurrentTurn() || !CanRunCombat())
        {
            return false;
        }
        // Only pause before playing the shared root. The player may already be part-way into
        // the default route when switching auto-play on.
        bool atRoot = PlayerTurnSetupRuntime.HasActivePage
            ? ReferenceEquals(_turnSetupResult, result)
            : SearchStampMatches(result.Stamp);
        if (!atRoot)
            return false;
        StopRun(PotionChoicePause);
        _runPaused = true;
        _automaticSearchPaused = true;
        _automaticSearchPausedTurn = result.StartTurn;
        _pauseCode = PotionChoicePause;
        _pauseReason = $"hp_saved={alternative.HpSaved}";
        _phase = CombatUiPhase.Paused;
        PublishSnapshot();
        ModLog.Info($"[Sts2Solver] CONTROLLER_POTION_CHOICE turn={result.StartTurn} {_pauseReason}");
        return true;
    }

    private static bool PotionAlternativeAllowed(CombatPotionChoice alternative)
    {
        if (alternative.RequiresEscapePermission && _theftPolicy == SearchTheftPolicy.PreserveResources)
            return false;
        SolverPotionSettings settings = SolverSettings.Current.Search.Potions;
        if (settings.DefaultMode == PotionUseMode.Smart && settings.Directives.Length == 0)
            return true;
        PotionStrategySnapshot policy = new(settings.DefaultMode, settings.Directives);
        foreach (ReplayedAction step in alternative.Plan.Actions)
        {
            if (step.Action.Kind != PlayerActionKind.UsePotion)
                continue;
            int slot = step.Action.PotionSlot;
            string id = Registry.Potion((ushort)(step.Before.Potions[slot] - 1)).NativeId;
            if (!policy.AllowsExplicitUse(slot, id, settings.DefaultMode, forceAllDisabled: false))
                return false;
        }
        return true;
    }

    internal static bool ExecutePotionAlternative()
    {
        RequireMainThread();
        bool currentRouteMatches = !PlayerTurnSetupRuntime.HasActivePage
            && _latestResult is { PotionAlternative: not null } retained && CurrentRouteMatches(retained);
        if (AvailablePotionChoice(currentRouteMatches) is not { PotionAlternative: { } alternative } primary)
            return false;

        CombatControllerResult selected = primary with
        {
            Plan = alternative.Plan,
            Outcome = alternative.Plan.Outcome,
            Stamp = alternative.Stamp,
            PotionAlternative = null,
            PreviousProjectedBattleHpLost = 0,
            ProjectedBattleHpLossIncrease = 0,
            RecalculatedAfterCompleteProjection = false,
        };
        if (PlayerTurnSetupRuntime.HasActivePage)
        {
            selected = selected with
            {
                TurnSetupChoices = alternative.Plan.RootSetupChoices,
                SetupPlayStamp = alternative.Stamp,
            };
            _tracker!.Observe(alternative.Plan.Root);
            _turnSetupResult = selected;
            _latestResult = selected;
            _latestStamp = selected.Stamp;
            if (!PlayerTurnSetupRuntime.TryStartDriving(deployAfterSetup: true, selected))
            {
                // Drive failures may discard the plan. Restore it only if it is still ours.
                if (ReferenceEquals(_turnSetupResult, selected))
                {
                    _turnSetupResult = primary;
                    _latestResult = primary;
                    _latestStamp = primary.Stamp;
                    _tracker!.Observe(primary.Plan.Root);
                }
                return false;
            }
            BeginExecution(runCombat: true);
            PublishSnapshot();
            return true;
        }

        BeginExecution(runCombat: true);
        _continuationSource = selected;
        StartDeployment(selected);
        return true;
    }
}
