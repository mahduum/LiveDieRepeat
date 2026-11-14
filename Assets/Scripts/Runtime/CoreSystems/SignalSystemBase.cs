using System;
using System.Linq;
using Runtime.ZoneGraphNavigationSystems;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Entities.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.VisualScripting;
using UnityEngine;
using UnityEngine.Jobs;
using UnityEngine.Scripting;

namespace Runtime.CoreSystems
{
    /*
     * can use singleton buffers for signals, don't need to be on systems:
     * public partial struct SingletonBufferSystem : ISystem
{
    public void OnCreate(ref SystemState state)
    {
        if (!SystemAPI.HasSingleton<SingletonBufferElement>())
        {
            Entity singletonEntity = state.EntityManager.CreateEntity();
            state.EntityManager.AddBuffer<SingletonBufferElement>(singletonEntity);
        }
    }
}

then signalTypeQueryPair.Value.GetSingletonBuffer<EntitySignalRange>().AsParallel().
     */

    /*
     * SIGNAL SYSTEM (prototype port of Unreal Mass signals: UMassSignalSubsystem + UMassSignalProcessorBase)
     * ----------------------------------------------------------------------------------------------------
     * Idea: a sender system writes "entity X received signal S" and every receiver system subscribed to S processes
     * those entities on its next update, grouped by archetype.
     * Implementation here:
     *   - senders keep two dynamic buffers on their own system entity: TSignal (e.g. CurrentLaneChangedSignal, one Entity per
     *     element) and EntitySignalRange (which slice of the TSignal buffer holds entities of one archetype),
     *   - SignalSystemBase.OnUpdate (receiver) queries all system entities having both buffers for each signal type,
     *     concatenates them, splits them by archetype using the ranges and calls SignalEntities(entities, signalType).
     * Known problems (prototype state):
     *   - OneSignalSystem.GetEntitySignalQueries builds the map with a default-constructed NativeHashMap (not allocated,
     *     Add throws) and is called several times per update,
     *   - ranges are relative to each sender buffer, but are applied to the concatenation of all buffers (wrong as soon as
     *     there are two senders); SignalEntities<T> always writes Begin = 0,
     *   - buffers are never cleared, so the same entities are re-signalled every frame and the buffers grow forever,
     *   - destroyed signalled entities make GetEntityStorageInfoLookup()[entity] throw,
     *   - the system entity is obtained by reinterpreting SystemHandle as Entity (relies on internal layout).
     * See the review notes for a more idiomatic ECS approach (enableable signal components).
     */
    /* Per signal type: how many entities and ranges were found in all sender buffers. */
    public struct SignalData
    {
        public int EntityCount;
        public int RangeCount;
    }
    
    /* (archetype, signal) pair - currently unused. */
    public struct SignalArchetypeKey : IEquatable<SignalArchetypeKey>
    {
        public EntityArchetype Archetype;
        public TypeIndex SignalType;

        public SignalArchetypeKey(EntityArchetype archetype, TypeIndex signalType)
        {
            Archetype = archetype;
            SignalType = signalType;
        }

        public bool Equals(SignalArchetypeKey other)
        {
            return Archetype.Equals(other.Archetype) && SignalType.Equals(other.SignalType);
        }

        public override bool Equals(object obj)
        {
            return obj is SignalArchetypeKey other && Equals(other);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(Archetype, SignalType);
        }
    }

    /* Receiver base: derive and implement GetEntitySignalQueries (which signal buffers to read) and
       SignalEntities (what to do with a batch of same-archetype entities that received a signal). */
    [RequireDerived]
    public abstract partial class SignalSystemBase : SystemBase
    {
        /* Sender helper: appends entities to the TSignal buffer of the CALLING system's entity and records a range.
           The calling system must have both a TSignal and an EntitySignalRange buffer on its system entity. */
        //TODO: MAKE THIS AS ROSLYN GENERATED CODE UTILITY TO USE INSIDE SIGNAL SENDING SYSTEMS:
        public static void SignalEntities<TSignal>(ref SystemState state, NativeList<Entity> entities) where TSignal : unmanaged, IBufferElementData
        {
            var signalBuffer = state.EntityManager.GetBuffer<TSignal>(state.SystemHandle).Reinterpret<Entity>();
            signalBuffer.AddRange(
                entities.AsArray()
            );

            var rangesBuffer = state.EntityManager.GetBuffer<EntitySignalRange>(state.SystemHandle);
            rangesBuffer.Add(new EntitySignalRange() {Begin = 0, End = signalBuffer.Length, IsProcessed = false});//this is incorrect.
        }
        
        public static void SignalEntities<TSignal>(ref SystemState state, NativeList<TSignal> entities) where TSignal : unmanaged, IBufferElementData
        {
            //todo first clear the buffer, but not here, for all unprocessed ranges, will need to 
            //...
            var signalBuffer = state.EntityManager.GetBuffer<TSignal>(state.SystemHandle);
            //todo add signal buffer exist check
            signalBuffer.AddRange(
                entities.AsArray()
            );

            var rangesBuffer = state.EntityManager.GetBuffer<EntitySignalRange>(state.SystemHandle);
            rangesBuffer.Add(new EntitySignalRange() {Begin = 0, End = signalBuffer.Length, IsProcessed = false});//this is incorrect.
        }
        
        /* Experiment: reads raw component data of unknown type via DynamicComponentTypeHandle. Unused. */
        public static void RetrieveComponents(EntityManager entityManager, EntityQuery query, SystemBase system)
        {
            // Create ArchetypeChunks from the query
            using var chunks = query.ToArchetypeChunkArray(Allocator.Temp);

            foreach (var chunk in chunks)
            {
                // Get all component types in the archetype, but I can use mapped type index. 
                NativeArray<ComponentType> componentTypes = chunk.Archetype.GetComponentTypes();

                foreach (var componentType in componentTypes)
                {
                    if (componentType.IsZeroSized)
                        continue;

                    // if (componentType.TypeIndex != my typeindex)
                    //     continue;

                    //or get from type index if it is what we have:
                    var th = ComponentType.FromTypeIndex(componentType.TypeIndex);
                    DynamicComponentTypeHandle typeHandle = system.GetDynamicComponentTypeHandle(componentType);

                    // If the chunk has this component type
                    if (chunk.Has(ref typeHandle))
                    {
                        // Get raw component data, when I don't know the type, 
                        var componentDataArray = chunk.GetDynamicComponentDataArrayReinterpret<Entity>(
                            ref typeHandle, UnsafeUtility.SizeOf<Entity>());

                        foreach (var componentData in componentDataArray)
                        {
                            // Process the raw component data
                            Debug.Log($"Component Data: {componentData}");
                        }
                    }
                }
            }
        }

        /* All queries must contain buffer entities for ranges and some signal. Each derived system will apply one operation characteristic to that system to all signals it was created for.
         This component may be simply assumed to exist with that signal buffer always, or we could do: Query<EntityRangeSignal, TSignal>*/
        protected abstract NativeHashMap<TypeIndex, EntityQuery> GetEntitySignalQueries();

        protected override void OnCreate()
        {
            //EntityManager.CreateEntity() todo create entity and check whether the system will be able to access as associated entity.
        }

        //NOTE: this solution goes over the all buffer entities that belong to the senders.
        protected sealed override void OnUpdate()
        {
            /*TODO only one archetype can exist in a buffer.
            */
            var allSignaledEntitiesCount = 0;
            var allRangesCount = 0;
            var signaledEntitiesCountBySignal =
                new NativeHashMap<TypeIndex, SignalData>(GetEntitySignalQueries().Count, Allocator.Temp);//query will have both buffers in order

            //count entities to be signaled
            foreach (var signalTypeQueryPair in
                     GetEntitySignalQueries()) //each query is per signal so there is no overlap, signal buffer may have a tag "Signal", but each buffer is from different sender
            {
                //each query can contain different archetypes of entities inside the buffer, but we are collecting chunks of buffers themselves,
                //there may be more than single buffer archetype, but they all respond to the same signal, each signaled entity buffer index should be paired with each range entity buffer index
                //what we need to be sorting are the archetypes of the entities inside the signal!
                using var
                    chunks = signalTypeQueryPair.Value
                        .ToArchetypeChunkArray(Allocator
                            .Temp); //archetype of dynamic buffer, all buffers of signaled entities sharing the same buffer type
                var signalType =
                    ComponentType.FromTypeIndex(signalTypeQueryPair
                        .Key); //query contains buffers of elements of given type, what if there should be entities in query queried for double buffers, for singals and ranges?
                var signalTypeHandle = GetDynamicComponentTypeHandle(signalType);
                var prevSignalEntitiesCount = allSignaledEntitiesCount;
                var prevRangesCount = allRangesCount;

                foreach (var chunk in chunks)//these are chunks of dynamic buffers
                {
                    //get buffer accessor for entities from the query
                    //in each buffer there will be exactly one of any archetype contiguously, two different buffers can have repeating archetype, there is more archetypes than signals
                    UnsafeUntypedBufferAccessor buffer = chunk.GetUntypedBufferAccessor(ref signalTypeHandle);
                    //counting all entities in that dyn buffer
                    allSignaledEntitiesCount += buffer.Length;

                    //get buffer accessor for ranges
                    var rangesHandle = GetBufferTypeHandle<EntitySignalRange>();
                    var rangesBuffer = chunk.GetBufferAccessor(ref rangesHandle);
                    //count ranges
                    allRangesCount += rangesBuffer.Length;
                }

                //add count for each type index separately //todo this might fail later, because the order of archetypes after ToArchetypeChunkArray is not guaranteed to remain the same.
                signaledEntitiesCountBySignal.Add(signalTypeQueryPair.Key,
                    new SignalData()
                    {
                        EntityCount = allSignaledEntitiesCount - prevSignalEntitiesCount,
                        RangeCount = allRangesCount - prevRangesCount,
                    });
            }

            //deprecated way of adding by archetype
            var signalArchetypesMap =
                new NativeParallelMultiHashMap<EntityArchetype, Entity>(allSignaledEntitiesCount, Allocator.Temp);
            /*
             * Each signal type series in a buffer was added as the same archetype, for each series of elements in that buffer an Entity range was added to mark the series of one archetype
             */
            foreach (var signalTypeQueryPair in
                     GetEntitySignalQueries()) //each query is per signal so there is no overlap, signal buffer may have a tag "Signal"
            {
                var signalsCount = signaledEntitiesCountBySignal[signalTypeQueryPair.Key].EntityCount;
                var signalRangesCount = signaledEntitiesCountBySignal[signalTypeQueryPair.Key].RangeCount;
                var signalEntities = new NativeArray<Entity>(signalsCount, Allocator.Temp);
                var signalRanges = new NativeArray<EntitySignalRange>(signalRangesCount, Allocator.Temp);
                
                using var chunks = signalTypeQueryPair.Value.ToArchetypeChunkArray(Allocator.Temp);//system entities that accidentally send same signal maybe of different archetypes, because Entity A might use simply more buffers than Entity B
                                                                                                                                //however the buffers will preserve consistent read within these archetypes.
                ComponentType signalType = ComponentType.FromTypeIndex(signalTypeQueryPair.Key);
                DynamicComponentTypeHandle signalTypeHandle = GetDynamicComponentTypeHandle(signalType);

                var signalsBegin = 0;
                var rangesChunksBegin = 0;

                //TODO: to make buffers smaller create them per signal archetype?
                foreach (var chunk in chunks)
                {
                    unsafe
                    {
                        UnsafeUntypedBufferAccessor signalsBuffer = chunk.GetUntypedBufferAccessor(ref signalTypeHandle);

                        for (int i = 0; i < signalsBuffer.Length; ++i)
                        {
                            var ptr = (Entity*) signalsBuffer.GetUnsafeReadOnlyPtrAndLength(i, out int length);
                            for (int j = 0; j < length; j++)
                            {
                                var entity = ptr[j];
                                signalEntities[signalsBegin + j] = entity;
                            }
                            signalsBegin += length;
                        }

                        var rangeBufferTypeHandle = GetBufferTypeHandle<EntitySignalRange>();//returns list of buffers
                        var rangesAccessor = chunk.GetBufferAccessor<EntitySignalRange>(ref rangeBufferTypeHandle);
                        for (int i = 0; i < rangesAccessor.Length; i++)
                        {
                            var rangesBuff = rangesAccessor[i];
                            for (int j = 0; j < rangesBuff.Length; j++)
                            {
                                signalRanges[rangesChunksBegin + j] = rangesBuff[j];
                            }
                            rangesChunksBegin += rangesBuff.Length;
                        }
                    }
                }
                
                //get same archetype for given signal under the same key
                var signalArchetypeSlicesMap =
                    new NativeParallelMultiHashMap<EntityArchetype, NativeSlice<Entity>>(signalRanges.Length, Allocator.Temp);
                
                //from buffers of entities and ranges, iterate all ranges (we know that we are still within same signal here):
                // ReSharper disable once ForCanBeConvertedToForeach
                for (var index = 0; index < signalRanges.Length; index++)
                {
                    var range = signalRanges[index];
                    var sameArchetypeSignals = signalEntities.Slice(range.Begin, range.End - range.Begin);
                    var archetype = GetEntityStorageInfoLookup()[signalEntities[range.Begin]].Chunk.Archetype;
                    signalArchetypeSlicesMap.Add(archetype, sameArchetypeSignals);
                    range.IsProcessed = true;//todo this is probably not needed
                    signalRanges[index] = range;
                }
                
                var archetypes = signalArchetypeSlicesMap.GetKeyArray(Allocator.Temp);
                
                foreach (var archetype in archetypes)
                {
                    var slices = signalArchetypeSlicesMap.GetValuesForKey(archetype);
                    var count = 0;

                    foreach (var slice in slices)
                    {
                        count += slice.Length;
                    }
                    
                    slices.Reset();
                    var signals = new NativeArray<Entity>(count, Allocator.Temp);
                    var copiedCount = 0;
                    var size = UnsafeUtility.SizeOf<Entity>();
                    foreach (var slice in slices)
                    {
                        unsafe
                        {
                            UnsafeUtility.MemCpy((byte*)signals.GetUnsafePtr() + copiedCount * size, slice.GetUnsafePtr(), slice.Length * size);
                        }
                        copiedCount += slice.Length;
                    }
                    
                    //send signal for each archetype separately:
                    SignalEntities(signals, signalTypeQueryPair.Key);
                }
                
                // TODO: when clearing buffers, for all unprocessed ranges, must update ranges of what was removed sooner in the list
                // for example, 
                
                
                // DEPRECATED (keeping for reference):
                //
                // var rangesBegin = 0;
                // var signalBuffersEntities = signalTypeQueryPair.Value.ToEntityArray(Allocator.Temp);
                //
                // //todo make another version of base since we have already called on chunks array, we could've sorted it there into different archetypes
                // foreach (var entity in signalBuffersEntities)
                // {
                //     //there is buffer for each signal, but each one is from different signal sender, but we are still in the same query, so the order is preserved. 
                //     var rangesBuffer = EntityManager.GetBuffer<EntitySignalRange>(entity)
                //         .ToNativeArray(Allocator
                //             .Temp); //this one will work only for first part of array, last value is the offset
                //     for (int i = 0; i < rangesBuffer.Length; i++)
                //     {
                //         var range = rangesBuffer[i];
                //         var begin = rangesBegin + range.Begin;
                //         var end = rangesBegin + range.End;
                //         var archetype = GetEntityStorageInfoLookup()[signalEntities[range.Begin]].Chunk.Archetype;
                //
                //         while (begin != end)
                //         {
                //             signalArchetypesMap.Add(archetype, signalEntities[begin]);
                //             begin++;
                //         }
                //
                //         range.IsProcessed = true;
                //     }
                //
                //     rangesBegin += rangesBuffer[^1].End;
                // }
                //
                // //signal by archetype collections, todo debug: check if we are still signaling the same types
                // foreach (var archetypeEntitiesPair in signalArchetypesMap)
                // {
                //     var archetypeCount = signalArchetypesMap.CountValuesForKey(archetypeEntitiesPair.Key);
                //     var signalEntitiesByArchetype = new NativeArray<Entity>(archetypeCount, Allocator.Temp);
                //     var valuesForKey = signalArchetypesMap.GetValuesForKey(archetypeEntitiesPair.Key);
                //     var index = 0;
                //     while (valuesForKey.MoveNext())
                //     {
                //         signalEntitiesByArchetype[index++] = valuesForKey.Current;
                //     }
                //
                //     SignalEntities(signalEntitiesByArchetype, signalTypeQueryPair.Key);
                //     //TODO: mark ranges as used so another system (supposedly signal sender) will know to clear the buffers
                //     //TODO: for sending signals, may use an entity with the buffer, and when it gets the array of entities to signal with the signal, it creates the range element by itself
                //     //this way system that sends the signal does not need to have its own buffers... but then how we sync adding to same one buffer? we may loose the ranges, because we dont know the order and we fill ranges based on current buffer size
                //     //TODO: do test code
                // }
                //
                // //clear all!!!
                // signalArchetypesMap.Clear();
            }
        }
        
        /* Older experimental variant of OnUpdate, unused. */
        private void OnUpdate2()
        {
            /*TODO consider but after measure performance changes since it is already called once I could have another system that used this instead of ranges.: 
            NativeList<ArchetypeChunk> archetypeChunks = SystemAPI.QueryBuilder().WithAll<ZoneGraphLaneLocationFragment>().Build()
                .ToArchetypeChunkListAsync(state.WorldUpdateAllocator, out var jobHandle);
            sort by: archetypeChunks[0].Archetype
            */
                
            var signaledEntitiesCount = 0;
            var signaledEntitiesCountBySignal =
                new NativeHashMap<TypeIndex, int>(GetEntitySignalQueries().Count, Allocator.Temp);

            //count entities to be signaled
            foreach (var signalTypeQueryPair in
                     GetEntitySignalQueries()) //each query is per signal so there is no overlap, signal buffer may have a tag "Signal", but each buffer is from different sender
            {
                using var
                    chunks = signalTypeQueryPair.Value
                        .ToArchetypeChunkArray(Allocator.Temp); //archetype of dynamic buffer, all buffers of signaled entities sharing the same buffer type
                
                var signalType =
                    ComponentType.FromTypeIndex(signalTypeQueryPair
                        .Key); //query contains buffers of elements of given type, what if there should be entities in query queried for double buffers, for singals and ranges?
                var signalTypeHandle = GetDynamicComponentTypeHandle(signalType);

                foreach (var chunk in chunks)
                {
                    unsafe
                    {
                        UnsafeUntypedBufferAccessor buffer = chunk.GetUntypedBufferAccessor(ref signalTypeHandle);
                        signaledEntitiesCount += buffer.Length;
                        
                        NativeArray<Entity> array = NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<Entity>(buffer.GetUnsafePtr(0),
                            buffer.Length, WorldUpdateAllocator);
                    }
                }
                
                var allSignaledEntitiesForSignal = new NativeArray<Entity>(signaledEntitiesCount, Allocator.Temp); 
                
                
                var signalArchetypesMap =
                    new NativeParallelMultiHashMap<EntityArchetype, Entity>(signaledEntitiesCount, Allocator.Temp);
                
                
                
                
                
            }

            /*
             * Each signal type series in a buffer was added as the same archetype, for each series of elements in that buffer an Entity range was added to mark the series of one archetype
             */
            foreach (var signalTypeQueryPair in
                     GetEntitySignalQueries()) //each query is per signal so there is no overlap, signal buffer may have a tag "Signal"
            {
                var signalEntitiesCount = signaledEntitiesCountBySignal[signalTypeQueryPair.Key];
                var signalArchetypesMap =
                    new NativeParallelMultiHashMap<EntityArchetype, Entity>(signaledEntitiesCount, Allocator.Temp);
                var signalEntities = new NativeArray<Entity>(signalEntitiesCount, Allocator.Temp);
                
                using var chunks = signalTypeQueryPair.Value.ToArchetypeChunkArray(Allocator.Temp);
                var signalType = ComponentType.FromTypeIndex(signalTypeQueryPair.Key);
                var signalTypeHandle = GetDynamicComponentTypeHandle(signalType);

                var signalsBegin = 0;

                foreach (var chunk in chunks)//attention, chunks may have different sorting than the original query and later reconstruction with ranges might fail
                {
                    unsafe
                    {
                        UnsafeUntypedBufferAccessor buffer = chunk.GetUntypedBufferAccessor(ref signalTypeHandle);
                        Entity* bufferPtr = (Entity*) buffer.GetUnsafeReadOnlyPtrAndLength(0, out int length);

                        for (int i = 0; i < length; i++)
                        {
                            signalEntities[signalsBegin + i] = bufferPtr[i];//this is based on the same sequence of adding entities by a given sender, by 
                        }

                        signalsBegin += length;
                    }
                }

                var rangesBegin = 0;
                var signalBuffersEntities = signalTypeQueryPair.Value.ToEntityArray(Allocator.Temp);

                //todo make another version of base since we have already called on chunks array, we could've sorted it there into different archetypes
                foreach (var entity in signalBuffersEntities)
                {
                    //there is buffer for each signal, but each one is from different signal sender, but we are still in the same query, so the order is preserved. 
                    var rangesBuffer = EntityManager.GetBuffer<EntitySignalRange>(entity)
                        .ToNativeArray(Allocator
                            .Temp); //this one will work only for first part of array, last value is the offset
                    for (int i = 0; i < rangesBuffer.Length; i++)
                    {
                        var range = rangesBuffer[i];
                        var begin = rangesBegin + range.Begin;
                        var end = rangesBegin + range.End;
                        var archetype = GetEntityStorageInfoLookup()[signalEntities[range.Begin]].Chunk.Archetype;

                        while (begin != end)
                        {
                            signalArchetypesMap.Add(archetype, signalEntities[begin]);
                            begin++;
                        }

                        range.IsProcessed = true;
                    }

                    rangesBegin += rangesBuffer[^1].End;
                }

                //signal by archetype collections, todo debug: check if we are still signaling the same types
                foreach (var archetypeEntitiesPair in signalArchetypesMap)
                {
                    var archetypeCount = signalArchetypesMap.CountValuesForKey(archetypeEntitiesPair.Key);
                    var signalEntitiesByArchetype = new NativeArray<Entity>(archetypeCount, Allocator.Temp);
                    var valuesForKey = signalArchetypesMap.GetValuesForKey(archetypeEntitiesPair.Key);
                    var index = 0;
                    while (valuesForKey.MoveNext())
                    {
                        signalEntitiesByArchetype[index++] = valuesForKey.Current;
                    }

                    SignalEntities(signalEntitiesByArchetype, signalTypeQueryPair.Key);
                    //TODO: mark ranges as used so another system (supposedly signal sender) will know to clear the buffers
                    //TODO: for sending signals, may use an entity with the buffer, and when it gets the array of entities to signal with the signal, it creates the range element by itself
                    //this way system that sends the signal does not need to have its own buffers... but then how we sync adding to same one buffer? we may loose the ranges, because we dont know the order and we fill ranges based on current buffer size
                    //TODO: do test code
                }

                //clear all!!!
                signalArchetypesMap.Clear();
            }
        }

        /*Todo */
        protected abstract void SignalEntities(NativeArray<Entity> entities, TypeIndex signalType);
    }

    //Used when signals are being sent to indicate consistent range of same archetype entities
    //need ranges of the same archetype
    //make entity responsible for adding signals, get the entity components
    /* [Begin, End) slice of a sender's signal buffer that contains entities of one archetype. */
    public struct EntitySignalRange : IBufferElementData
    {
        public bool IsProcessed;//todo remove field? //todo this is probably not needed
        public int Begin;
        public int End;
    }
    
    /* Signal buffer element: "SignaledEntity changed its current lane" (Mass: UE::Mass::Signals::CurrentLaneChanged). */
    public struct CurrentLaneChangedSignal : IBufferElementData//may have entities of different archetypes
    {
        public Entity SignaledEntity;
    }
}