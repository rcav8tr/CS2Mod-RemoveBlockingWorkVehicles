using Game;
using Game.Common;
using Game.Objects;
using Game.SceneFlow;
using Game.Tools;
using Game.Vehicles;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine.Scripting;

namespace RemoveBlockingWorkVehicles
{
    /// <summary>
    /// System to remove work vehicles that are blocking other vehicles.
    /// </summary>
    public partial class RemoveBlockersSystem : GameSystemBase
    {
        /// <summary>
        /// Job to remove work vehicles that are blocking other vehicles.
        /// </summary>
        [BurstCompile]
        private struct RemoveBlockersJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle                      EntityTypeHandle;
            [ReadOnly] public ComponentTypeHandle<Blocker>          ComponentTypeHandleBlocker;

            [ReadOnly] public ComponentLookup<Controller>           ComponentLookupController;
            [ReadOnly] public ComponentLookup<Moving>               ComponentLookupMoving;
            [ReadOnly] public ComponentLookup<Transform>            ComponentLookupTransform;
            [ReadOnly] public ComponentLookup<WorkVehicle>          ComponentLookupWorkVehicle;
            [ReadOnly] public BufferLookup<LayoutElement>           BufferLookupLayoutElement;

            [ReadOnly] public EntityCommandBuffer.ParallelWriter    EntityCommandBuffer;

            /// <summary>
            /// Job execution.
            /// </summary>
            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                // Get arrays.
                NativeArray<Entity > entities = chunk.GetNativeArray(EntityTypeHandle);
                NativeArray<Blocker> blockers = chunk.GetNativeArray(ref ComponentTypeHandleBlocker);

                // Do each blocker.
                for (int i = 0; i < blockers.Length; i++)
                {
                    // The blocker must be defined and must be a work vehicle.
                    Entity blocker = blockers[i].m_Blocker;
                    if (blocker != Entity.Null &&
                        ComponentLookupWorkVehicle.HasComponent(blocker) &&
                        ComponentLookupMoving.TryGetComponent(blocker, out Moving moving))
                    {
                        // The blocker must be stationary OR
                        // the blocker must be moving and be more than 40 meters from the vehicle being blocked.
                        // This gives a nearby moving work vehicle a chance to get out of the way on its own.
                        // A moving work vehicle farther away should not be blocking but for unknown reasons
                        // sometimes a work vehicle goes out into the area and is still blocking.
                        float blockerVelocity = math.sqrt(moving.m_Velocity.x * moving.m_Velocity.x + moving.m_Velocity.z * moving.m_Velocity.z);
                        const float VelocityLimit = 0.1f;
                        if (blockerVelocity < VelocityLimit ||
                            (blockerVelocity >= VelocityLimit && ComputeVehicleDistance(entities[i], blocker) > 40f))
                        {
                            // The blocker can be and often will be a trailer on a vehicle.
                            // The blocker to delete is either: 1) the blocker directly or 2) the blocker's controller.
                            Entity blockerToDelete = blocker;
                            if (ComponentLookupController.TryGetComponent(blocker, out Controller controller) &&
                                controller.m_Controller != Entity.Null)
                            {
                                blockerToDelete = controller.m_Controller;
                            }

                            // Check if the blocker to delete has layout elements.
                            if (BufferLookupLayoutElement.TryGetBuffer(blockerToDelete, out DynamicBuffer<LayoutElement> layoutElements) &&
                                layoutElements.IsCreated)
                            {
                                // Delete all the layout elements, which always includes the blocker to delete.
                                foreach (LayoutElement layoutElement in layoutElements)
                                {
                                    EntityCommandBuffer.AddComponent<Deleted>(unfilteredChunkIndex, layoutElement.m_Vehicle);
                                }
                            }
                            else
                            {
                                // Delete the individual blocker.
                                EntityCommandBuffer.AddComponent<Deleted>(unfilteredChunkIndex, blockerToDelete);
                            }
                        }
                    }
                }
            }

            /// <summary>
            /// Compute the distance between two vehicles.
            /// </summary>
            private float ComputeVehicleDistance(Entity vehicle1, Entity vehicle2)
            {
                // Get the position of both vehicles.
                if (ComponentLookupTransform.TryGetComponent(vehicle1, out Transform transform1) &&
                    ComponentLookupTransform.TryGetComponent(vehicle2, out Transform transform2))
                {
                    // Distance is square root of sum of squares of orthogonal differences in positions.
                    float distanceX = transform1.m_Position.x - transform2.m_Position.x;
                    float distanceZ = transform1.m_Position.z - transform2.m_Position.z;
                    return math.sqrt(distanceX * distanceX + distanceZ * distanceZ);
                }

                // Cannot compute distance.
                // This should never happen.
                return 0f;
            }
        }

        // Other systems.
        private EndFrameBarrier _endFrameBarrier;

        /// <summary>
        /// Initialize this system.
        /// </summary>
        [Preserve]
        protected override void OnCreate()
        {
            Mod.log.Info($"{nameof(RemoveBlockersSystem)}.{nameof(OnCreate)}");

            base.OnCreate();

            // Get other systems.
            _endFrameBarrier = World.GetOrCreateSystemManaged<EndFrameBarrier>();
        }

        // Run once every about 2-3 game minutes.
        [Preserve] public override int GetUpdateInterval(SystemUpdatePhase phase) => 512;
        
        // Run at a different offset than other systems with the same interval.
        [Preserve] public override int GetUpdateOffset(SystemUpdatePhase phase) => 29;

        /// <summary>
        /// Called once every update interval.
        /// </summary>
        [Preserve]
        protected override void OnUpdate()
        {
            // Skip if not in a game.
            if (GameManager.instance.gameMode != GameMode.Game)
            {
                return;
            }

            // Define query to get vehicles with a blocker.
            // The vehicle being blocked will never itself be a work vehicle because this query excludes work vehicles.
            EntityQuery queryVehiclesWithBlocker = SystemAPI.QueryBuilder()
                .WithAll<Vehicle, Blocker>()
                .WithNone<WorkVehicle>()
                .WithNone<Deleted, Temp>()
                .Build();

            // Create the job to remove blockers.
            RemoveBlockersJob removeBlockersJob = new()
            {
                EntityTypeHandle            = SystemAPI.GetEntityTypeHandle(),
                ComponentTypeHandleBlocker  = SystemAPI.GetComponentTypeHandle  <Blocker      >(true),
                ComponentLookupController   = SystemAPI.GetComponentLookup      <Controller   >(true),
                ComponentLookupMoving       = SystemAPI.GetComponentLookup      <Moving       >(true),
                ComponentLookupTransform    = SystemAPI.GetComponentLookup      <Transform    >(true),
                ComponentLookupWorkVehicle  = SystemAPI.GetComponentLookup      <WorkVehicle  >(true),
                BufferLookupLayoutElement   = SystemAPI.GetBufferLookup         <LayoutElement>(true),
                EntityCommandBuffer         = _endFrameBarrier.CreateCommandBuffer().AsParallelWriter(),
            };

            // Schedule the job to remove blockers.
            // Execute the job in parallel (i.e. job uses multiple threads, if available).
            // Parallel threads execute much faster than a single thread.
            base.Dependency = JobChunkExtensions.ScheduleParallel(removeBlockersJob, queryVehiclesWithBlocker, base.Dependency);
			_endFrameBarrier.AddJobHandleForProducer(base.Dependency);
        }
    }
}
