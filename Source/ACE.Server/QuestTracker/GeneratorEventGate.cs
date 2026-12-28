using ACE.Server.Managers;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// Whether the server would have an event-gated generator switched off right now. The same test as <c>WorldObject.CheckEventStatus</c> /
    /// <c>HandleStatusStaged</c> (GeneratorTimeType Event), read from the live <see cref="EventManager"/>:
    /// <list type="bullet">
    /// <item>no event name: the generator is never gated (<c>CheckEventStatus</c> returns first);</item>
    /// <item>an event the server does not know (<see cref="EventManager.IsEventAvailable"/> false): ungated too, <c>CheckEventStatus</c> returns before it decides anything;</item>
    /// <item>otherwise the generator is disabled when the event is not enabled, or is not started (<see cref="EventManager.IsEventStarted"/>, which also applies the
    /// event's time window and a Drift Tier hold, and starts or stops the event when its window says so, as the generator's own check does).</item>
    /// </list>
    /// Called at lookup time, never cached: see <see cref="WorldWcidPlacements.Gated"/>. What the lookup does with the answer is in <see cref="GatedPlacements.Live"/>: it prefers places that spawn now, and falls back to the event-only ones when there are none.
    /// </summary>
    internal static class GeneratorEventGate
    {
        public static bool IsOff(string generatorEvent)
        {
            if (string.IsNullOrEmpty(generatorEvent))
                return false;

            if (!EventManager.IsEventAvailable(generatorEvent))
                return false;

            return !EventManager.IsEventEnabled(generatorEvent) || !EventManager.IsEventStarted(generatorEvent, null, null);
        }
    }
}
