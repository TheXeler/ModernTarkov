using EFT;
using UnityEngine;

namespace ModernTarkov.Compatibility
{
    internal sealed class UnstuckSearch
    {
        internal enum Result { Unavailable, CurrentPositionUsable, NoDestination, Found }

        private const float SearchRadius = 3f;
        private const float RingSpacing = 0.25f;
        private const float MaximumHeightChange = 0.28f;
        private const float GroundVariation = 0.13f;
        private const float DirectionDistance = 0.55f;
        private const float LandingLift = 0.10f;
        private const float GroundClearance = 0.04f;
        private const float MinimumGroundNormal = 0.87f;

        private readonly RaycastHit[] hits = new RaycastHit[32];
        private readonly Collider[] overlaps = new Collider[32];
        private readonly Vector3[] directions = new Vector3[4];
        private Transform playerRoot;
        private int groundMask;
        private int collisionMask;
        private float radius;
        private float nativeGroundNormal;
        private float nativeStepHeight;

        internal Result FindFor(Player player, out Vector3 destination)
        {
            destination = default;
            var movement = player.MovementContext;
            var controller = player.CharacterController;
            // SimpleCharacterController.detectCollisions throws. The physics queries use their own collision mask.
            if (controller == null || controller.radius <= 0 || movement.GroundMask == 0)
                return Result.Unavailable;

            Physics.SyncTransforms();
            playerRoot = ((Component)player).transform;
            groundMask = movement.GroundMask;
            collisionMask = (int)LayerMaskClass.PlayerCollisionsMask | groundMask;
            radius = controller.radius + 0.02f;
            nativeGroundNormal = Mathf.Cos(Mathf.Clamp(controller.slopeLimit, 0, 89) * Mathf.Deg2Rad);
            nativeStepHeight = Mathf.Max(GroundVariation, controller.stepOffset);

            Quaternion facing = Quaternion.Euler(0, player.Rotation.x, 0);
            directions[0] = facing * Vector3.forward;
            directions[1] = -directions[0];
            directions[2] = facing * Vector3.right;
            directions[3] = -directions[2];

            Vector3 root = movement.TransformPosition;
            Vector3 currentFeet = movement.PlayerColliderCenter - Vector3.up * (controller.height * 0.5f);
            float currentHeight = Mathf.Max(controller.height, radius * 2);
            if (TryGround(currentFeet, currentFeet.y, MaximumHeightChange, nativeGroundNormal, out var groundY))
            {
                Vector3 currentFloor = currentFeet;
                currentFloor.y = groundY;
                foreach (var direction in directions)
                {
                    if (CanWalk(currentFloor, direction, currentHeight, checkingDestination: false))
                        return Result.CurrentPositionUsable;
                }
            }

            MovementContext.CalculatePoseLevelValues(1f, controller.center, controller.skinWidth, false,
                out float standingHeight, out _);
            standingHeight = Mathf.Max(standingHeight, currentHeight);
            Vector3 feetToRoot = root - currentFeet;
            float bestDistanceSquared = float.PositiveInfinity;

            for (float ring = RingSpacing; ring <= SearchRadius && ring * ring <= bestDistanceSquared; ring += RingSpacing)
            {
                int sampleCount = Mathf.CeilToInt(2f * Mathf.PI * ring / RingSpacing);
                for (int i = 0; i < sampleCount; i++)
                {
                    float angle = i * (2f * Mathf.PI / sampleCount);
                    Vector3 sample = currentFeet + new Vector3(Mathf.Cos(angle) * ring, 0, Mathf.Sin(angle) * ring);
                    if (!TryFloor(sample, currentFeet.y, out var floor) ||
                        (floor - currentFeet).sqrMagnitude >= bestDistanceSquared ||
                        !HasClearance(floor, standingHeight, GroundClearance) ||
                        !HasClearance(floor, standingHeight, LandingLift) ||
                        !HasRoomInAllDirections(floor, standingHeight) || CrossesWall(currentFeet, floor))
                        continue;

                    bestDistanceSquared = (floor - currentFeet).sqrMagnitude;
                    destination = floor + feetToRoot + Vector3.up * LandingLift;
                }
            }

            return float.IsPositiveInfinity(bestDistanceSquared) ? Result.NoDestination : Result.Found;
        }

        private bool HasRoomInAllDirections(Vector3 floor, float height)
        {
            foreach (var direction in directions)
            {
                if (!CanWalk(floor, direction, height, checkingDestination: true))
                    return false;
            }

            return true;
        }

        private bool CanWalk(Vector3 start, Vector3 direction, float height, bool checkingDestination)
        {
            Vector3 middle = start + direction * (DirectionDistance * 0.5f);
            Vector3 end = start + direction * DirectionDistance;
            if (checkingDestination)
            {
                if (!TryFloor(middle, start.y, out middle) || !TryFloor(end, start.y, out end) ||
                    Mathf.Abs(middle.y - start.y) > GroundVariation || Mathf.Abs(end.y - start.y) > GroundVariation)
                    return false;
            }
            else if (!TryGround(middle, start.y, nativeStepHeight, nativeGroundNormal, out middle.y) ||
                     !TryGround(end, middle.y, nativeStepHeight, nativeGroundNormal, out end.y))
            {
                return false;
            }

            return HasClearance(middle, height, GroundClearance) && HasClearance(end, height, GroundClearance) &&
                CanSweep(start, middle, direction, height) && CanSweep(middle, end, direction, height);
        }

        private bool CanSweep(Vector3 from, Vector3 to, Vector3 direction, float height)
        {
            from.y = Mathf.Max(from.y, to.y);
            GetCapsule(from, height, GroundClearance, out var bottom, out var top);
            int count = Physics.CapsuleCastNonAlloc(bottom, top, radius, direction, hits, DirectionDistance * 0.5f,
                collisionMask, QueryTriggerInteraction.Ignore);
            return !HasObstacle(count);
        }

        private bool TryFloor(Vector3 point, float referenceHeight, out Vector3 floor)
        {
            floor = point;
            if (!TryGround(point, referenceHeight, MaximumHeightChange, MinimumGroundNormal, out floor.y))
                return false;

            foreach (var direction in directions)
            {
                if (!TryGround(floor + direction * (radius * 0.7f), floor.y, GroundVariation, MinimumGroundNormal, out _))
                    return false;
            }

            return true;
        }

        private bool TryGround(Vector3 point, float referenceHeight, float tolerance, float minimumNormal, out float height)
        {
            height = 0;
            point.y = referenceHeight + tolerance + 0.01f;
            int count = Physics.RaycastNonAlloc(point, Vector3.down, hits, tolerance * 2 + 0.02f,
                groundMask, QueryTriggerInteraction.Ignore);
            if (count == hits.Length)
                return false;

            int closest = -1;
            for (int i = 0; i < count; i++)
            {
                if (IsObstacle(hits[i].collider) && (closest < 0 || hits[i].distance < hits[closest].distance))
                    closest = i;
            }

            if (closest < 0 || hits[closest].normal.y < minimumNormal)
                return false;

            height = hits[closest].point.y;
            return Mathf.Abs(height - referenceHeight) <= tolerance;
        }

        private bool HasClearance(Vector3 floor, float height, float lift)
        {
            GetCapsule(floor, height, lift, out var bottom, out var top);
            int count = Physics.OverlapCapsuleNonAlloc(bottom, top, radius, overlaps, collisionMask,
                QueryTriggerInteraction.Ignore);
            if (count == overlaps.Length)
                return false;

            for (int i = 0; i < count; i++)
            {
                if (IsObstacle(overlaps[i]))
                    return false;
            }

            return true;
        }

        private void GetCapsule(Vector3 floor, float height, float lift, out Vector3 bottom, out Vector3 top)
        {
            bottom = floor + Vector3.up * (radius + lift);
            top = bottom + Vector3.up * Mathf.Max(0, height - radius * 2);
        }

        private bool CrossesWall(Vector3 origin, Vector3 destination)
        {
            Vector3 back = origin - destination;
            float distance = back.magnitude;
            float testDistance = distance - radius - 0.25f;
            if (testDistance <= 0)
                return false;

            // Allow space to get out of the obstacle immediately around the starting capsule.
            destination.y += 0.65f;
            int count = Physics.RaycastNonAlloc(destination, back / distance, hits, testDistance, collisionMask,
                QueryTriggerInteraction.Ignore);
            return HasObstacle(count);
        }

        private bool HasObstacle(int count)
        {
            if (count == hits.Length)
                return true;

            for (int i = 0; i < count; i++)
            {
                if (IsObstacle(hits[i].collider))
                    return true;
            }

            return false;
        }

        private bool IsObstacle(Collider collider)
        {
            return collider != null && !collider.transform.IsChildOf(playerRoot);
        }
    }
}
