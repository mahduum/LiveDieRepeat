using Unity.Burst;
using Unity.Entities;

namespace Runtime.CoreSystems
{
    /*
     * SIGNALS (idiomatic ECS version of Unreal Mass signals)
     * ------------------------------------------------------
     * A signal is an enableable tag component that is baked onto every entity that can receive it, DISABLED by default.
     *
     *   Raise   : any sender (main thread or Burst job) enables it on the target entity:
     *               - in an IJobEntity for its own entity: an EnabledRefRW<TSignal> parameter and [WithPresent(typeof(TSignal))],
     *                 without which the job would only visit entities whose signal is already raised,
     *               - for any other entity: signalLookup.SetComponentEnabled(entity, true), in parallel jobs with
     *                 [NativeDisableParallelForRestriction] on the lookup.
     *             Neither is a structural change.
     *   Receive : receiver systems live in SignalReceiverSystemGroup and simply query WithAll<TSignal>() - a query only
     *             matches entities whose TSignal is ENABLED, already grouped into chunks by archetype
     *             (what the old EntitySignalRange/archetype sorting re-implemented by hand).
     *   Clear   : SignalClearSystem disables all signals right after the receiver group.
     *
     * Frame timeline (all inside SimulationSystemGroup):
     *   [SignalReceiverSystemGroup] -> [SignalClearSystem] -> ...senders (e.g. ZoneGraphPathFollowSystem)...
     * A signal raised by a sender in frame N is therefore processed by every receiver exactly once, at the start of
     * frame N + 1. Several raises of the same signal on one entity within a frame coalesce into one (Mass behaves the same).
     * Receivers must not raise signals themselves (they would be cleared before anyone reads them); a receiver that needs
     * to notify others can raise in a system placed after SignalClearSystem.
     *
     * Adding a new signal: declare `struct MySignal : IComponentData, IEnableableComponent {}`, bake it disabled on the
     * receiving entities (see ZoneGraphAgentAuthoring) and add one job to SignalClearSystem.
     */

    /* Raised by ZoneGraphPathFollowSystem when an agent moved onto another lane (Mass: CurrentLaneChanged). */
    public struct CurrentLaneChangedSignal : IComponentData, IEnableableComponent
    {
    }

    /* Raised by ZoneGraphPathFollowSystem when an agent reached the end of its short path (Mass: FollowPointPathDone).
       Also by ZoneGraphPublishSystem when a new graph requires a new path; that is before the receivers, so they see it in the same frame. */
    public struct FollowPointPathDoneSignal : IComponentData, IEnableableComponent
    {
    }

    /* All signal receivers update here, early in the simulation, right after the fixed steps: physics would otherwise wait for their jobs on the main thread in
       frames with several steps. A signal that is raised in a fixed step is therefore received in the same frame. */
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(FixedStepSimulationSystemGroup))]
    public partial class SignalReceiverSystemGroup : ComponentSystemGroup
    {
    }

    /* Disables every signal after all receivers had a chance to process it. Done in jobs: EntityManager.SetComponentEnabled
       would make the main thread wait for every job that uses the signals. */
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(SignalReceiverSystemGroup))]
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    public partial struct SignalClearSystem : ISystem
    {
        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        public void OnUpdate(ref SystemState state)
        {
            state.Dependency = new ClearLaneChangedJob().ScheduleParallel(state.Dependency);
            state.Dependency = new ClearPathDoneJob().ScheduleParallel(state.Dependency);
        }

        // An EnabledRefRW parameter matches only entities whose signal is enabled, so only raised signals are touched.
        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private partial struct ClearLaneChangedJob : IJobEntity
        {
            private void Execute(EnabledRefRW<CurrentLaneChangedSignal> signal) => signal.ValueRW = false;
        }

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private partial struct ClearPathDoneJob : IJobEntity
        {
            private void Execute(EnabledRefRW<FollowPointPathDoneSignal> signal) => signal.ValueRW = false;
        }
    }
}
