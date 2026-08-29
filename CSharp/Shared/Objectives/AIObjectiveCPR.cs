using Barotrauma;
using Barotrauma.Extensions;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using System;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
namespace AI_NPCs.Shared.AI.Objectives;

public class AIObjectiveCPR : AIObjective
{
    private sealed class WorldPositionTarget : ISpatialEntity
    {
        public Vector2 Position { get; }
        public Vector2 WorldPosition { get; }
        public Vector2 SimPosition { get; }
        public Submarine Submarine => null;

        public WorldPositionTarget(Vector2 worldPosition)
        {
            Position = worldPosition;
            WorldPosition = worldPosition;
            SimPosition = ConvertUnits.ToSimUnits(worldPosition);
        }
    }

    public override Identifier Identifier { get; set; } = "cpr".ToIdentifier();

    public override bool AllowInAnySub => true;
    public override bool KeepDivingGearOn => true;
    public override bool AllowWhileHandcuffed => false;
    public override bool ForceRun => true;
    public override bool AllowAutomaticItemUnequipping => false;
    public override bool CanBeCompleted => true;
    public override bool AbandonWhenCannotCompleteSubObjectives => false;
    public override bool PrioritizeIfSubObjectivesActive => true;
    public override bool AllowOutsideSubmarine => true;

    public readonly Character Target;
    public string StatusText { get; private set; } = "";
    public string FailureReason { get; private set; } = "";

    private AIObjectiveGoTo approachObjective;
    private bool cprStarted;
    private bool finished;
    private bool approachFailed;
    private bool observingAfterResuscitation;
    private float observationTimer;
    private const float ApproachCloseEnough = 80f;
    private const float StartCPRDistance = 170f;
    private const float PostResuscitationObservationTime = 7f;

    public AIObjectiveCPR(Character character, Character target, AIObjectiveManager manager, float priorityModifier = 1f)
        : base(character, manager, priorityModifier)
    {
        Target = target;
        if (Target == null)
        {
            FailureReason = "missing target";
            Abandon = true;
            LogFail($"created with nil target {CharacterStateText()}");
            return;
        }
        LogStep($"created target={TargetText()} {CharacterStateText()}");
    }

    public override float GetPriority()
    {
        Priority = finished || Abandon ? 0f : 120f;
        return Priority;
    }

    public override bool CheckObjectiveState()
    {
        IsCompleted = finished;
        return IsCompleted;
    }

    public override void Act(float deltaTime)
    {
        if (finished || Abandon) { return; }

        if (!IsCPRAvailable())
        {
            if (cprStarted && CanObserveAfterResuscitation())
            {
                ObserveAfterResuscitation(deltaTime);
                return;
            }
            CompleteCPR("cpr no longer available");
            return;
        }

        if (observingAfterResuscitation)
        {
            observingAfterResuscitation = false;
            observationTimer = 0f;
            LogStep($"target relapsed; resuming CPR target={TargetText()} {CharacterStateText()}");
        }

        if (approachFailed)
        {
            FailCPR("could not reach target");
            return;
        }

        if (!IsCloseEnoughToStart())
        {
            TryAddApproachObjective();
            return;
        }

        RemoveSubObjective(ref approachObjective);
        KeepCPRGoing(deltaTime);
    }

    private void TryAddApproachObjective()
    {
        if (approachObjective != null) { return; }

        WorldPositionTarget approachTarget = new WorldPositionTarget(Target.WorldPosition);
        bool added = TryAddSubObjective(ref approachObjective,
            () => new AIObjectiveGoTo(approachTarget, character, objectiveManager)
            {
                AllowGoingOutside = true,
                AlwaysUseEuclideanDistance = true,
                UseDistanceRelativeToAimSourcePos = false,
                ExtraDistanceWhileSwimming = 0f,
                ExtraDistanceOutsideSub = 0f,
                CloseEnough = ApproachCloseEnough,
                DialogueIdentifier = AIObjectiveGoTo.DialogCannotReachPatient,
                TargetName = Target.DisplayName
            },
            onCompleted: () =>
            {
                LogStep($"approach completed target={TargetText()} {CharacterStateText()}");
                RemoveSubObjective(ref approachObjective);
            },
            onAbandon: () =>
            {
                LogFail($"approach abandoned target={TargetText()} {CharacterStateText()}");
                RemoveSubObjective(ref approachObjective);
                approachFailed = true;
            });

        if (added)
        {
            LogStep($"approach queued target={TargetText()} waypoint={VecText(approachTarget.WorldPosition)} closeEnough={ApproachCloseEnough:0.0} {CharacterStateText()}");
        }
    }

    private void KeepCPRGoing(float deltaTime)
    {
        SteeringManager?.Reset();
        Target.AIController?.SteeringManager?.Reset();

        if (character.SelectedCharacter != Target)
        {
            character.SelectCharacter(Target);
            Target.AnimController?.ResetPullJoints();
        }

        character.AnimController.Anim = AnimController.Animation.CPR;

        if (!cprStarted)
        {
            cprStarted = true;
            LogStep($"started target={TargetText()} dist={DistanceToTarget():0.0} {CharacterStateText()}");
        }

    }

    private void ObserveAfterResuscitation(float deltaTime)
    {
        RemoveSubObjective(ref approachObjective);
        SteeringManager?.Reset();
        Target.AIController?.SteeringManager?.Reset();

        if (character.SelectedCharacter != Target)
        {
            character.SelectCharacter(Target);
        }
        if (character.AnimController.Anim == AnimController.Animation.CPR)
        {
            character.AnimController.Anim = AnimController.Animation.None;
        }

        if (!observingAfterResuscitation)
        {
            observingAfterResuscitation = true;
            observationTimer = 0f;
            LogStep($"observing after resuscitation target={TargetText()} duration={PostResuscitationObservationTime:0.0} {CharacterStateText()}");
        }

        observationTimer += deltaTime;

        if (observationTimer >= PostResuscitationObservationTime)
        {
            CompleteCPR("resuscitation stable");
        }
    }

    private bool IsCPRAvailable()
    {
        return Target != null &&
            !Target.Removed &&
            !Target.IsDead &&
            (Target.IsUnconscious || Target.Stun > 0f);
    }

    private bool CanObserveAfterResuscitation()
    {
        return Target != null && !Target.Removed && !Target.IsDead;
    }

    private bool IsCloseEnoughToStart()
    {
        if (Target == null) { return false; }
        if (character.SelectedCharacter == Target) { return true; }
        if (Target.CanBeHealedBy(character, checkFriendlyTeam: false)) { return true; }
        if (character.CanInteractWith(Target, StartCPRDistance, false)) { return true; }
        return DistanceToTarget() <= StartCPRDistance;
    }

    private float DistanceToTarget()
    {
        if (Target == null || character == null) { return float.MaxValue; }
        return Vector2.Distance(character.WorldPosition, Target.WorldPosition);
    }

    private void CompleteCPR(string reason)
    {
        StatusText = reason;
        LogStep($"completed reason={reason} target={TargetText()} {CharacterStateText()}");
        StopCPR();
        RemoveSubObjective(ref approachObjective);
        finished = true;
    }

    private void FailCPR(string reason)
    {
        FailureReason = reason;
        LogFail($"failed reason={reason} target={TargetText()} {CharacterStateText()}");
        StopCPR();
        RemoveSubObjective(ref approachObjective);
        Abandon = true;
    }

    private void StopCPR()
    {
        if (character?.AnimController?.Anim == AnimController.Animation.CPR)
        {
            character.AnimController.Anim = AnimController.Animation.None;
        }
        if (character?.SelectedCharacter == Target)
        {
            character.DeselectCharacter();
        }
        SteeringManager?.Reset();
    }

    private string CharacterStateText()
    {
        string botName = character == null ? "nil" : character.Name.ToString();
        return $"bot={botName} hull={character?.CurrentHull?.ToString() ?? "nil"} sub={character?.Submarine?.ToString() ?? "nil"} pos={VecText(character?.WorldPosition ?? Vector2.Zero)}";
    }

    private string TargetText()
    {
        if (Target == null) { return "nil"; }
        return $"{Target.Name} id={Target.ID} hull={Target.CurrentHull?.ToString() ?? "nil"} sub={Target.Submarine?.ToString() ?? "nil"} pos={VecText(Target.WorldPosition)} dead={Target.IsDead} unconscious={Target.IsUnconscious} stun={Target.Stun:0.0}";
    }

    private static string VecText(Vector2 value)
    {
        return $"({value.X:0.0},{value.Y:0.0})";
    }

    private void LogStep(string message)
    {
        LuaCsLogger.LogMessage("[AI_NPC CPR/C#/STEP] " + message);
    }

    private void LogFail(string message)
    {
        LuaCsLogger.LogMessage("[AI_NPC CPR/C#/FAIL] " + message);
    }

    public override void Reset()
    {
        cprStarted = false;
        finished = false;
        approachFailed = false;
        observingAfterResuscitation = false;
        observationTimer = 0f;
        StopCPR();
        RemoveSubObjective(ref approachObjective);
    }

    public override void OnAbandon()
    {
        LogFail($"abandoned target={TargetText()} reason={FailureReason} {CharacterStateText()}");
        StopCPR();
        RemoveSubObjective(ref approachObjective);
        base.OnAbandon();
    }

    public override void OnCompleted()
    {
        StopCPR();
        RemoveSubObjective(ref approachObjective);
        base.OnCompleted();
    }

    public override void OnDeselected()
    {
        StopCPR();
        base.OnDeselected();
    }
}
