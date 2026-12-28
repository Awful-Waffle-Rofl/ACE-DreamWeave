namespace ACE.Server.QuestTracker;

/// <summary>
/// The part of a step the player chose to be led to (request op ChoosePart): the tracked guide's id, the step's id and the part's id.
/// Held in memory on the player and never stored. <see cref="QuestTrackerFocus"/> honours it only while that step is current and that part is open,
/// so a stale one does nothing; the player forgets it when the primary quest is rewritten to another value.
/// </summary>
public sealed record QuestPartChoice(string GuideId, string StepId, string PartId);
