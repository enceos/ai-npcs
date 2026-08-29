using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

#if CLIENT
using Microsoft.Xna.Framework;
#endif
[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
namespace AI_NPCs.Shared.AI.Objectives;


class AIObjectiveChatCommands : AIObjective {

	public string WaitForCompletion = "";
	public Action WaitForCompletionAction = null;

	// Settings this property I think is redundant.
	public override Identifier Identifier { get; set; } = "chat_commands".ToIdentifier();

	// These properties are required so the objective isn't skipped immediately.
	public override bool AllowInAnySub => true;
	public override bool KeepDivingGearOn => true;
	public override bool AllowWhileHandcuffed => false;
	public override bool AllowOutsideSubmarine => true;
	//public override bool ForceRun => false;

	public override bool CanBeCompleted => true;
	public override bool AllowAutomaticItemUnequipping  => false;
	public override bool AbandonWhenCannotCompleteSubObjectives => false;
	public override bool PrioritizeIfSubObjectivesActive => false;
	//private Submarine mySubmarine = null;

	public bool Hurry = false;
	public bool KeepActiveWithoutSubObjectives = false;

	public AIObjectiveChatCommands(
		Character character,
		AIObjectiveManager manager,
		float priorityModifier
	) : base(
		character,
		manager,
		priorityModifier
	) {
		//LuaCsLogger.LogMessage($"Constructor");
		/*foreach (var submarine in Submarine.Loaded)
		{
			if (submarine.TeamID == character.TeamID)
			{
				this.mySubmarine = submarine;
				break;
			}
		}

		if(mySubmarine == null)
			this.Abandon = true;*/
	}

	public override void Act(float deltaTime)
	{
		//LuaCsLogger.LogMessage($"Acting");
		
		/*bool WaitingForOtherOrder = false;
		if(WaitForCompletion != "")
		{
			LuaCsLogger.LogMessage("WaitForCompletion: " + WaitForCompletion);
			foreach(var objective in objectiveManager.Objectives)
			{
				LuaCsLogger.LogMessage($"Looking for matching objective: " + objective.Identifier.ToString());
				if(objective.Identifier.ToString() == WaitForCompletion)
				{
					LuaCsLogger.LogMessage($"Found other order we're waiting on.");
					WaitingForOtherOrder = true;
					break;
				}
			}
		}

		if(!WaitingForOtherOrder)
		{
			//PrioritizeIfSubObjectivesActive = true;
			//WaitForCompletion = "";
			WaitForCompletionAction?.Invoke();
			//WaitForCompletionAction = null;
		}*/
	}
	
	public override void Reset()
	{
		if(hasBeenChecked)
		{
			//LuaCsLogger.LogMessage($"hasBeenChecked = true");
		}
		else
		{
			//LuaCsLogger.LogMessage($"hasBeenChecked = false");
		}
		//base.Reset();
		//LuaCsLogger.LogMessage($"Resetting");
	}

	public override float GetPriority()
	{
		if(hasBeenChecked)
		{
			//LuaCsLogger.LogMessage($"hasBeenChecked = true");
		}
		else
		{
			//LuaCsLogger.LogMessage($"hasBeenChecked = false");
		}

		foreach(var obj in SubObjectives)
		{
			//LuaCsLogger.LogMessage(obj.Identifier.ToString());
		}


		/*bool WaitingForOtherOrder = false;
		if(WaitForCompletion != "")
		{
			foreach(var objective in objectiveManager.Objectives)
			{
				if(objective.Identifier == WaitForCompletion)
				{
					LuaCsLogger.LogMessage($"Found other order we're waiting on.");
					WaitingForOtherOrder = true;
					Priority = 10f;
					return Priority;
				}
			}
		}

		if(!WaitingForOtherOrder)
		{
			//PrioritizeIfSubObjectivesActive = true;
			WaitForCompletion = "";
			WaitForCompletionAction?.Invoke();
			WaitForCompletionAction = null;
		}*/


		// A persistent order such as HUNT can remain installed while a newer chat
		// task temporarily takes control. Only suppress this supervisor when it has
		// no runnable work of its own; otherwise the child runs at the normal chat
		// priority and the awaited order remains available to resume afterwards.
		bool hasRunnableChatWork = SubObjectives.Any() || KeepActiveWithoutSubObjectives;
		bool waitingForOtherOrder = false;
		if(WaitForCompletion != "")
		{
			//LuaCsLogger.LogMessage("WaitForCompletion: " + WaitForCompletion);
			foreach(var order in character.CurrentOrders)
			{
				//LuaCsLogger.LogMessage($"Looking for matching order: " + order.Identifier.ToString());
				if(order.Identifier.ToString() == WaitForCompletion)
				{
					//LuaCsLogger.LogMessage($"Found other order we're waiting on.");
					waitingForOtherOrder = true;
					if (!hasRunnableChatWork)
					{
						return 0f;
					}
					break;
				}
			}
			/*if(character.GetCurrentOrderWithTopPriority()?.Identifier.Value == WaitForCompletion)
			{
				LuaCsLogger.LogMessage("Found matching current order.");
				WaitingForOtherOrder = true;
			}*/
			/*foreach(var objective in objectiveManager.Objectives)
			{
				LuaCsLogger.LogMessage($"Looking for matching objective: " + objective.Identifier.ToString());
				if(objective.Identifier.ToString() == WaitForCompletion)
				{
					LuaCsLogger.LogMessage($"Found other order we're waiting on.");
					WaitingForOtherOrder = true;
					return 0f;
				}
			}*/
		}

		// Do not release an awaited-order continuation in the middle of a temporary
		// child. If the awaited order disappeared, finish the child first, then let
		// the continuation run on the first idle supervisor tick.
		if(!waitingForOtherOrder && !hasRunnableChatWork)
		{
			//PrioritizeIfSubObjectivesActive = true;
			//WaitForCompletion = "";
			WaitForCompletionAction?.Invoke();
			//WaitForCompletionAction = null;
			hasRunnableChatWork = SubObjectives.Any() || KeepActiveWithoutSubObjectives;
		}

		//LuaCsLogger.LogMessage("Not waiting for an order to complete.");
		/*if(WaitForCompletion != "")
		{
			Priority = 10f;
			//PrioritizeIfSubObjectivesActive = false;
			LuaCsLogger.LogMessage("Waiting for order to complete: " + WaitForCompletion);
			return Priority;
		}*/

		

		if(hasRunnableChatWork)
		{
			if(Hurry)
			{
				Priority = 120f;
			}
			else
			{
				Priority = 50f;
			}
		}
		else
		{
			//LuaCsLogger.LogMessage("No subobjectives.");
			Priority = 0f;
		}
		//LuaCsLogger.LogMessage(Priority.ToString());
		return Priority;
	}

	public override void Update(float deltaTime)
	{
		//ForceHighestPriority = true;
		base.Update(deltaTime);
		//LuaCsLogger.LogMessage($"Updating");
	}

	public override bool CheckObjectiveState() {
		IsCompleted = !KeepActiveWithoutSubObjectives && !SubObjectives.Any() && string.IsNullOrEmpty(WaitForCompletion);
		return IsCompleted;
	}

	public override void OnAbandon() {
		base.OnAbandon();
		//LuaCsLogger.LogMessage($"Abandon");
		SteeringManager?.Reset();
	}

	public override void OnCompleted() {
		base.OnCompleted();
		//LuaCsLogger.LogMessage($"Completed");
		SteeringManager?.Reset();
	}

	public override void OnDeselected() {
		//LuaCsLogger.LogMessage($"Deselected");
		base.OnDeselected();
	}

	public override void OnSelected() {
		//LuaCsLogger.LogMessage($"Selected");
		base.OnSelected();
	}

	public void AddNewSubObjective(AIObjective objective, bool addFirst = false)
	{
		IsCompleted = false;
		Abandon = false;
		if (addFirst)
		{
			subObjectives.Insert(0, objective);
		}
		else
		{
			subObjectives.Add(objective);
		}
	}

	public void RemoveSubObjective(AIObjective objective)
	{
		if (objective == null) { return; }
		objective.Abandon = true;
		objective.IsCompleted = true;
		subObjectives.Remove(objective);
		SteeringManager?.Reset();
	}

}
