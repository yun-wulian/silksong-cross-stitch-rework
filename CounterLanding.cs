using System.Collections.Generic;
using UnityEngine;

namespace CrossStitchRework;

internal static class CounterLanding
{
    private const int TerrainLayerMask = 8448;
    private const float WallInset = 0.35f;
    private const float GroundContactDistance = 0.16f;
    private const float ContactInset = 0.025f;
    private const float WalkableNormalY = 0.5f;
    // OverlapBox includes contact padding beyond its geometric box in this Unity version.
    private const float OverlapPadding = 0.015f;

    private static readonly ContactFilter2D SolidTerrain = new()
    {
        layerMask = TerrainLayerMask,
        useLayerMask = true,
        useTriggers = false,
    };
    private static readonly Collider2D[] Obstructions = new Collider2D[1];
    private static readonly List<Collider2D> NearbyTerrain = new();
    private static readonly PhysicsShapeGroup2D Shapes = new();
    private static readonly List<Vector2> Vertices = new();
    private static readonly List<float> Boundaries = new();

    internal static Vector2 Resolve(Vector2 origin, Vector2 requested, Bounds? standingBounds)
    {
        float offset = requested.x - origin.x;
        if (Mathf.Abs(offset) <= Mathf.Epsilon) return origin;

        Physics2D.SyncTransforms();
        float direction = Mathf.Sign(offset);
        float distance = ClampBeforeWall(origin, direction, Mathf.Abs(offset));
        if (standingBounds is Bounds bounds && distance > 0f)
        {
            distance = FindFooting(bounds, direction, distance);
        }
        return new Vector2(origin.x + direction * distance, origin.y);
    }

    private static float ClampBeforeWall(Vector2 origin, float direction, float distance)
    {
        foreach (RaycastHit2D hit in Physics2D.RaycastAll(origin, Vector2.right * direction, distance, TerrainLayerMask))
        {
            if (hit.collider != null && !hit.collider.isTrigger && hit.distance > Mathf.Epsilon)
            {
                return Mathf.Max(0f, hit.distance - WallInset);
            }
        }
        return distance;
    }

    private static float FindFooting(Bounds bounds, float direction, float distance)
    {
        Vector2 size = (Vector2)bounds.size - Vector2.one * (2f * ContactInset);
        if (size.x <= 0f || size.y <= 0f) return 0f;

        Vector2 center = bounds.center;
        Vector2 travel = Vector2.right * (direction * distance);
        if (CanStand(center + travel, size)) return distance;

        float halfWidth = size.x * 0.5f;
        float foot = center.y - size.y * 0.5f;
        float head = center.y + size.y * 0.5f;
        float floor = foot - (GroundContactDistance + ContactInset);
        Vector2 corridor = new(center.x + travel.x * 0.5f, (floor + head) * 0.5f);
        Vector2 corridorSize = new(distance + size.x, head - floor);
        Physics2D.OverlapBox(corridor, corridorSize, 0f, SolidTerrain, NearbyTerrain);

        Boundaries.Clear();
        Boundaries.Add(0f);
        foreach (Collider2D terrain in NearbyTerrain)
        {
            terrain.GetShapes(Shapes);
            var toWorld = Shapes.localToWorldMatrix;
            bool walkable = !SteepSlope.IsSteepSlope(terrain);
            for (int index = 0; index < Shapes.shapeCount; index++)
            {
                Shapes.GetShapeVertices(index, Vertices);
                for (int i = 0; i < Vertices.Count; i++) Vertices[i] = toWorld.MultiplyPoint3x4(Vertices[i]);
                AddShapeBoundaries(Shapes.GetShape(index), walkable);
            }
        }
        NearbyTerrain.Clear();
        Boundaries.Sort();

        // Floor and obstruction boundaries delimit the intervals to test. A narrow interval gets its own test.
        float farther = distance;
        for (int i = Boundaries.Count - 1; i >= 0; i--)
        {
            float nearer = Boundaries[i];
            if (nearer == farther) continue;
            float safe = (nearer + farther) * 0.5f;
            if (!AtDistance(safe))
            {
                safe = nearer;
                if (!AtDistance(safe))
                {
                    farther = nearer;
                    continue;
                }
            }
            for (int iteration = 0; iteration < 16; iteration++)
            {
                float midpoint = (safe + farther) * 0.5f;
                if (midpoint == safe || midpoint == farther) break;
                if (AtDistance(midpoint)) safe = midpoint;
                else farther = midpoint;
            }
            return safe;
        }
        return 0f;

        bool AtDistance(float x) => CanStand(center + Vector2.right * (direction * x), size);

        void AddShapeBoundaries(PhysicsShape2D shape, bool walkable)
        {
            float radius = shape.radius;
            if (shape.shapeType == PhysicsShapeType2D.Circle)
            {
                var blocked = new HorizontalSpan();
                IncludeCircle(ref blocked, Vertices[0], radius + OverlapPadding, foot, head);
                AddBlocked(blocked);
                if (walkable) AddSupportArc(Vertices[0], radius);
                return;
            }

            bool polygon = shape.shapeType == PhysicsShapeType2D.Polygon;
            var obstruction = new HorizontalSpan();
            int edgeCount = polygon ? Vertices.Count : Vertices.Count - 1;
            for (int i = 0; i < edgeCount; i++)
            {
                Vector2 start = Vertices[i];
                Vector2 end = Vertices[(i + 1) % Vertices.Count];
                Vector2 edge = end - start;
                Vector2 normal = new Vector2(-edge.y, edge.x).normalized;

                float padding = radius + OverlapPadding;
                Vector2 outward = normal * padding;
                IncludeEdge(ref obstruction, start + outward, end + outward, foot, head);
                IncludeEdge(ref obstruction, start - outward, end - outward, foot, head);
                IncludeCircle(ref obstruction, start, padding, foot, head);
                IncludeCircle(ref obstruction, end, padding, foot, head);
                if (!polygon)
                {
                    AddBlocked(obstruction);
                    obstruction = new HorizontalSpan();
                }

                if (!walkable) continue;
                if (Mathf.Abs(normal.y) >= WalkableNormalY)
                {
                    var support = new HorizontalSpan();
                    IncludeEdge(ref support, start, end, floor, foot);
                    AddSupport(support);
                    if (radius > 0f)
                    {
                        Vector2 up = normal * (Mathf.Sign(normal.y) * radius);
                        support = new HorizontalSpan();
                        IncludeEdge(ref support, start + up, end + up, floor, foot);
                        AddSupport(support);
                    }
                }
                AddSupportArc(start, radius);
                AddSupportArc(end, radius);
            }
            if (polygon) AddBlocked(obstruction);
        }

        void AddSupportArc(Vector2 point, float radius)
        {
            if (radius <= 0f) return;
            float low = Mathf.Max(radius * WalkableNormalY, floor - point.y);
            float high = Mathf.Min(radius, foot - point.y);
            if (low > high) return;

            float outer = Mathf.Sqrt(Mathf.Max(0f, radius * radius - low * low));
            float inner = Mathf.Sqrt(Mathf.Max(0f, radius * radius - high * high));
            AddSupport(new HorizontalSpan(point.x - outer, point.x - inner));
            AddSupport(new HorizontalSpan(point.x + inner, point.x + outer));
        }

        void AddSupport(HorizontalSpan span)
        {
            if (span.Min > span.Max) return;
            AddBoundary(span.Min - halfWidth);
            AddBoundary(span.Max - halfWidth);
            AddBoundary(span.Min);
            AddBoundary(span.Max);
            AddBoundary(span.Min + halfWidth);
            AddBoundary(span.Max + halfWidth);
        }

        void AddBlocked(HorizontalSpan span)
        {
            if (span.Min > span.Max) return;
            AddBoundary(span.Min - halfWidth);
            AddBoundary(span.Max + halfWidth);
        }

        void AddBoundary(float x)
        {
            float offset = (x - center.x) * direction;
            if (offset > 0f && offset < distance) Boundaries.Add(offset);
        }
    }

    private struct HorizontalSpan(float min, float max)
    {
        public HorizontalSpan() : this(float.PositiveInfinity, float.NegativeInfinity) { }
        public float Min = min;
        public float Max = max;

        public void Include(float a, float b)
        {
            Min = Mathf.Min(Min, Mathf.Min(a, b));
            Max = Mathf.Max(Max, Mathf.Max(a, b));
        }
    }

    private static void IncludeCircle(ref HorizontalSpan span, Vector2 center, float radius, float low, float high)
    {
        float vertical = Mathf.Max(0f, Mathf.Max(low - center.y, center.y - high));
        if (vertical > radius) return;

        float width = Mathf.Sqrt(Mathf.Max(0f, radius * radius - vertical * vertical));
        span.Include(center.x - width, center.x + width);
    }

    private static void IncludeEdge(ref HorizontalSpan span, Vector2 start, Vector2 end, float low, float high)
    {
        if (start.y > end.y) (start, end) = (end, start);
        if (end.y < low || start.y > high) return;

        float height = end.y - start.y;
        if (height > 0f)
        {
            float left = Mathf.Lerp(start.x, end.x, (low - start.y) / height);
            float right = Mathf.Lerp(start.x, end.x, (high - start.y) / height);
            span.Include(left, right);
        }
        else
        {
            span.Include(start.x, end.x);
        }
    }

    private static bool CanStand(Vector2 center, Vector2 size)
    {
        float foot = center.y - size.y * 0.5f;
        float halfWidth = size.x * 0.5f;
        // Like the hero's grounding check, any of the three rays can support the stance.
        if (!HasSupport(center.x, foot) && !HasSupport(center.x - halfWidth, foot) && !HasSupport(center.x + halfWidth, foot))
        {
            return false;
        }
        return Physics2D.OverlapBox(center, size, 0f, SolidTerrain, Obstructions) == 0;
    }

    private static bool HasSupport(float x, float foot)
    {
        return Helper.IsRayHittingNoTriggers(new Vector2(x, foot), Vector2.down, GroundContactDistance + ContactInset,
                   TerrainLayerMask, out RaycastHit2D hit)
               && hit.normal.y >= WalkableNormalY && !SteepSlope.IsSteepSlope(hit.collider);
    }
}
