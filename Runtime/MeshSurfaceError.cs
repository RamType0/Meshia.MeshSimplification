using System;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;
using static Unity.Mathematics.math;

namespace Meshia.MeshSimplification
{
    /// <summary>Estimates geometric distances between triangle mesh surfaces.</summary>
    public static class MeshSurfaceError
    {
        /// <summary>Bidirectional sampled surface distances in mesh-local units.</summary>
        public readonly struct Measurement
        {
            /// <summary>Square root of the mean of the two area-weighted directional mean squared distances.</summary>
            public double Rms { get; }
            /// <summary>Largest sampled distance in either direction, not an upper bound on the true maximum.</summary>
            public double SampledMax { get; }

            internal Measurement(double rms, double sampledMax)
            {
                Rms = rms;
                SampledMax = sampledMax;
            }
        }

        /// <summary>Compares two mesh surfaces in a shared mesh-local coordinate system.</summary>
        /// <remarks>
        /// Call on the Unity main thread with readable meshes. This method is synchronous and
        /// allocates working memory. It does not modify the inputs or apply transforms, skinning,
        /// or blend shapes. Three interior points per nondegenerate triangle are sampled.
        /// </remarks>
        /// <exception cref="ArgumentNullException">A mesh is null or destroyed.</exception>
        /// <exception cref="ArgumentException">A mesh is unreadable, has no nondegenerate triangles, or has a non-finite vertex referenced by a triangle.</exception>
        public static Measurement Measure(Mesh source, Mesh destination)
        {
            var forward = new DirectedError();
            var reverse = new DirectedError();
            AccumulatePair(source, destination, ref forward, ref reverse);
            return Finish(forward, reverse);
        }

        /// <summary>Compares corresponding mesh pairs by index and combines their surface errors.</summary>
        /// <remarks>
        /// Each pair must share its own mesh-local coordinate system and use the same units as
        /// the other pairs. Distances are only measured within a pair. Triangle area is pooled
        /// across pairs separately for each direction. See <see cref="Measure(Mesh, Mesh)"/> for
        /// mesh requirements and sampling details.
        /// </remarks>
        /// <exception cref="ArgumentNullException">A list is null or a mesh is null or destroyed.</exception>
        /// <exception cref="ArgumentException">The lists are empty or differ in length, or a mesh is invalid.</exception>
        public static Measurement Measure(IReadOnlyList<Mesh> sources, IReadOnlyList<Mesh> destinations)
        {
            if (sources == null)
            {
                throw new ArgumentNullException(nameof(sources));
            }
            if (destinations == null)
            {
                throw new ArgumentNullException(nameof(destinations));
            }
            if (sources.Count == 0)
            {
                throw new ArgumentException("At least one mesh pair is required.", nameof(sources));
            }
            if (sources.Count != destinations.Count)
            {
                throw new ArgumentException("The mesh lists must have the same length.", nameof(destinations));
            }

            var forward = new DirectedError();
            var reverse = new DirectedError();
            for (int i = 0; i < sources.Count; i++)
            {
                AccumulatePair(sources[i], destinations[i], ref forward, ref reverse);
            }
            return Finish(forward, reverse);
        }

        private static void AccumulatePair(Mesh source, Mesh destination, ref DirectedError forward, ref DirectedError reverse)
        {
            var sourceTriangles = ReadTriangles(source, nameof(source));
            var destinationTriangles = ReadTriangles(destination, nameof(destination));
            Accumulate(sourceTriangles, destinationTriangles, ref forward);
            Accumulate(destinationTriangles, sourceTriangles, ref reverse);
        }

        private static Measurement Finish(DirectedError forward, DirectedError reverse)
        {
            double rms = sqrt((forward.WeightedSquaredError / forward.Area + reverse.WeightedSquaredError / reverse.Area) / 2);
            double sampledMax = sqrt(max(forward.MaxSquaredError, reverse.MaxSquaredError));
            return new Measurement(rms, sampledMax);
        }

        private static Triangle[] ReadTriangles(Mesh mesh, string parameterName)
        {
            if (mesh == null)
            {
                throw new ArgumentNullException(parameterName);
            }
            if (!mesh.isReadable)
            {
                throw new ArgumentException($"{mesh.name}: mesh is not readable", parameterName);
            }
            var vertices = mesh.vertices;
            var triangles = new List<Triangle>();
            for (int subMesh = 0; subMesh < mesh.subMeshCount; subMesh++)
            {
                if (mesh.GetTopology(subMesh) != MeshTopology.Triangles)
                {
                    continue;
                }
                int[] indices = mesh.GetIndices(subMesh, applyBaseVertex: true);
                for (int i = 0; i < indices.Length; i += 3)
                {
                    var triangle = new Triangle(Position(indices[i]), Position(indices[i + 1]), Position(indices[i + 2]));
                    if (triangle.NormalSquared > 0)
                    {
                        triangles.Add(triangle);
                    }
                }
            }
            return triangles.Count > 0 ? triangles.ToArray() : throw new ArgumentException($"{mesh.name}: no nondegenerate triangles", parameterName);

            double3 Position(int index)
            {
                Vector3 vertex = vertices[index];
                var position = new double3(vertex.x, vertex.y, vertex.z);
                return all(isfinite(position)) ? position : throw new ArgumentException($"{mesh.name}: nonfinite vertex {index}", parameterName);
            }
        }

        private static void Accumulate(Triangle[] samples, Triangle[] target, ref DirectedError error)
        {
            var tree = new TriangleTree(target, 0, target.Length);
            foreach (var triangle in samples)
            {
                // Three interior quadrature points, each representing one third of the triangle area.
                double weight = sqrt(triangle.NormalSquared) / 6;
                error.Add(tree.NearestSquared((4 * triangle.A + triangle.B + triangle.C) / 6, double.PositiveInfinity), weight);
                error.Add(tree.NearestSquared((triangle.A + 4 * triangle.B + triangle.C) / 6, double.PositiveInfinity), weight);
                error.Add(tree.NearestSquared((triangle.A + triangle.B + 4 * triangle.C) / 6, double.PositiveInfinity), weight);
            }
        }

        private struct DirectedError
        {
            internal double Area;
            internal double WeightedSquaredError;
            internal double MaxSquaredError;

            internal void Add(double squaredError, double weight)
            {
                Area += weight;
                WeightedSquaredError += weight * squaredError;
                MaxSquaredError = max(MaxSquaredError, squaredError);
            }
        }

        private readonly struct Triangle
        {
            internal readonly double3 A;
            internal readonly double3 B;
            internal readonly double3 C;
            internal readonly double3 Normal;
            internal readonly double NormalSquared;
            internal double3 Min => min(A, min(B, C));
            internal double3 Max => max(A, max(B, C));

            internal Triangle(double3 a, double3 b, double3 c)
            {
                A = a;
                B = b;
                C = c;
                Normal = cross(b - a, c - a);
                NormalSquared = lengthsq(Normal);
            }

            internal double DistanceSquared(double3 point)
            {
                // The normal component of point - A/B/C drops out of these edge tests.
                if (dot(cross(B - A, point - A), Normal) >= 0 &&
                    dot(cross(C - B, point - B), Normal) >= 0 &&
                    dot(cross(A - C, point - C), Normal) >= 0)
                {
                    double heightNumerator = dot(point - A, Normal);
                    return heightNumerator * heightNumerator / NormalSquared;
                }
                return min(SegmentDistanceSquared(A, B, point),
                    min(SegmentDistanceSquared(B, C, point), SegmentDistanceSquared(C, A, point)));
            }

            private static double SegmentDistanceSquared(double3 start, double3 end, double3 point)
            {
                double3 edge = end - start;
                double3 offset = point - start;
                return lengthsq(offset - saturate(dot(offset, edge) / lengthsq(edge)) * edge);
            }
        }

        private sealed class TriangleTree
        {
            private const int LeafSize = 8;
            private readonly Triangle[] triangles;
            private readonly double3 lowerBounds;
            private readonly double3 upperBounds;
            private readonly int start;
            private readonly int count;
            private readonly TriangleTree left;
            private readonly TriangleTree right;

            internal TriangleTree(Triangle[] triangles, int start, int count)
            {
                this.triangles = triangles;
                this.start = start;
                this.count = count;
                lowerBounds = triangles[start].Min;
                upperBounds = triangles[start].Max;
                for (int i = start + 1; i < start + count; i++)
                {
                    lowerBounds = min(lowerBounds, triangles[i].Min);
                    upperBounds = max(upperBounds, triangles[i].Max);
                }
                if (count > LeafSize)
                {
                    double3 span = upperBounds - lowerBounds;
                    int axis = span.x >= span.y && span.x >= span.z ? 0 : span.y >= span.z ? 1 : 2;
                    Array.Sort(triangles, start, count, CentroidOrders[axis]);
                    int leftCount = count / 2;
                    left = new TriangleTree(triangles, start, leftCount);
                    right = new TriangleTree(triangles, start + leftCount, count - leftCount);
                }
            }

            private static readonly IComparer<Triangle>[] CentroidOrders =
            {
                Comparer<Triangle>.Create((a, b) => (a.A.x + a.B.x + a.C.x).CompareTo(b.A.x + b.B.x + b.C.x)),
                Comparer<Triangle>.Create((a, b) => (a.A.y + a.B.y + a.C.y).CompareTo(b.A.y + b.B.y + b.C.y)),
                Comparer<Triangle>.Create((a, b) => (a.A.z + a.B.z + a.C.z).CompareTo(b.A.z + b.B.z + b.C.z)),
            };

            internal double NearestSquared(double3 point, double best)
            {
                if (left == null)
                {
                    for (int i = start; i < start + count; i++)
                    {
                        best = min(best, triangles[i].DistanceSquared(point));
                    }
                    return best;
                }

                var near = left;
                var far = right;
                double nearBound = near.BoundSquared(point);
                double farBound = far.BoundSquared(point);
                if (farBound < nearBound)
                {
                    (near, far) = (far, near);
                    (nearBound, farBound) = (farBound, nearBound);
                }
                if (nearBound < best)
                {
                    best = near.NearestSquared(point, best);
                }
                if (farBound < best)
                {
                    best = far.NearestSquared(point, best);
                }
                return best;
            }

            private double BoundSquared(double3 point)
            {
                return lengthsq(point - clamp(point, lowerBounds, upperBounds));
            }
        }
    }
}
