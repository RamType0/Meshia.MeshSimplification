using NUnit.Framework;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace Meshia.MeshSimplification.Tests
{
    public class BoxMeshSimplifierTests
    {
        static Mesh GetPrimitiveMesh(PrimitiveType type)
        {
            var gameObject = GameObject.CreatePrimitive(type);
            var mesh = gameObject.GetComponent<MeshFilter>().sharedMesh;
            Object.DestroyImmediate(gameObject);
            return mesh;
        }

        [TestCase("sync")]
        [TestCase("async")]
        [TestCase("batch")]
        public async Task ShouldSimplifyOnlyInsideBoxAndPreserveOutsideTriangles(string entryPoint)
        {
            var source = GetPrimitiveMesh(PrimitiveType.Sphere);
            var box = new SimplificationBox
            {
                Center = new Vector3(0f, 0.35f, 0f),
                Size = new Vector3(2f, 0.7f, 2f),
                Rotation = Vector3.zero,
            };
            var boxes = new[] { box };
            var target = new MeshSimplificationTarget
            {
                Kind = MeshSimplificationTargetKind.RelativeTriangleCount,
                Value = 0.2f,
            };
            var options = MeshSimplifierOptions.Default;
            options.PreserveBorderEdges = true;
            var destination = new Mesh();

            try
            {
                switch (entryPoint)
                {
                    case "sync":
                        BoxMeshSimplifier.Simplify(source, target, options, boxes, destination);
                        break;
                    case "async":
                        await BoxMeshSimplifier.SimplifyAsync(source, target, options, boxes, destination);
                        break;
                    case "batch":
                        BoxMeshSimplifier.SimplifyBatch(new (Mesh, MeshSimplificationTarget, MeshSimplifierOptions, BitArray, IReadOnlyList<SimplificationBox>, Mesh)[]
                        {
                            (source, target, options, null, boxes, destination),
                        });
                        break;
                    default:
                        Assert.Fail($"Unexpected entry point: {entryPoint}");
                        break;
                }

                ClassifyTriangles(source, box, out var srcOutsideTriangles, out var srcInsideTriangleCount);
                ClassifyTriangles(destination, box, out var dstOutsideTriangles, out var dstInsideTriangleCount);

                Assert.Greater(srcOutsideTriangles.Count, 0);
                Assert.Greater(srcInsideTriangleCount, 0);
                Assert.Greater(dstInsideTriangleCount, 0);
                Assert.Less(dstInsideTriangleCount, srcInsideTriangleCount, "Triangles inside the box should be simplified.");
                Assert.AreEqual(srcOutsideTriangles.Count, dstOutsideTriangles.Count, "Outside and boundary triangle count must remain unchanged.");

                var remainingDstOutside = new List<TriangleSignature>(dstOutsideTriangles);
                foreach (var srcTri in srcOutsideTriangles)
                {
                    int matchIndex = remainingDstOutside.FindIndex(dstTri => srcTri.ApproximatelyEquals(dstTri));
                    Assert.GreaterOrEqual(matchIndex, 0, "Expected outside/boundary triangle with identical position, normal, and UV was not preserved.");
                    remainingDstOutside.RemoveAt(matchIndex);
                }

                Assert.AreEqual(0, CountOpenPositionalEdges(source), "Precondition: source sphere should have no open positional edges.");
                Assert.AreEqual(0, CountOpenPositionalEdges(destination), "Simplified mesh should remain watertight along box boundaries without gaps.");
            }
            finally
            {
                Object.Destroy(destination);
            }
        }

        [Test]
        public void ShouldLeaveMeshUnchangedWhenBoxContainsNoVertices()
        {
            var source = GetPrimitiveMesh(PrimitiveType.Sphere);
            var boxes = new[]
            {
                new SimplificationBox
                {
                    Center = new Vector3(100f, 100f, 100f),
                    Size = Vector3.one,
                    Rotation = Vector3.zero,
                },
            };
            var target = new MeshSimplificationTarget
            {
                Kind = MeshSimplificationTargetKind.RelativeVertexCount,
                Value = 0.2f,
            };
            var destination = new Mesh();

            try
            {
                BoxMeshSimplifier.Simplify(source, target, MeshSimplifierOptions.Default, boxes, destination);
                Assert.AreEqual(source.vertexCount, destination.vertexCount);
                Assert.AreEqual(source.triangles.Length, destination.triangles.Length);
            }
            finally
            {
                Object.Destroy(destination);
            }
        }

        [Test]
        public void ShouldMatchStandardSimplificationWhenBoxesEmpty()
        {
            var source = GetPrimitiveMesh(PrimitiveType.Sphere);
            var target = new MeshSimplificationTarget
            {
                Kind = MeshSimplificationTargetKind.RelativeVertexCount,
                Value = 0.5f,
            };
            var standardDestination = new Mesh();
            var emptyBoxesDestination = new Mesh();

            try
            {
                MeshSimplifier.Simplify(source, target, MeshSimplifierOptions.Default, standardDestination);
                BoxMeshSimplifier.Simplify(source, target, MeshSimplifierOptions.Default, System.Array.Empty<SimplificationBox>(), emptyBoxesDestination);

                Assert.AreEqual(standardDestination.vertexCount, emptyBoxesDestination.vertexCount);
                CollectionAssert.AreEqual(standardDestination.triangles, emptyBoxesDestination.triangles);
                CollectionAssert.AreEqual(standardDestination.vertices, emptyBoxesDestination.vertices);
            }
            finally
            {
                Object.Destroy(standardDestination);
                Object.Destroy(emptyBoxesDestination);
            }
        }

        readonly struct VertexSignature
        {
            public readonly Vector3 Position;
            public readonly Vector3 Normal;
            public readonly Vector2 Uv;

            public VertexSignature(Vector3 position, Vector3 normal, Vector2 uv)
            {
                Position = position;
                Normal = normal;
                Uv = uv;
            }

            public bool ApproximatelyEquals(VertexSignature other, float tolerance = 1e-5f)
            {
                return (Position - other.Position).sqrMagnitude <= tolerance * tolerance &&
                       (Normal - other.Normal).sqrMagnitude <= tolerance * tolerance &&
                       (Uv - other.Uv).sqrMagnitude <= tolerance * tolerance;
            }
        }

        readonly struct TriangleSignature
        {
            public readonly VertexSignature V0;
            public readonly VertexSignature V1;
            public readonly VertexSignature V2;

            public TriangleSignature(VertexSignature v0, VertexSignature v1, VertexSignature v2)
            {
                V0 = v0;
                V1 = v1;
                V2 = v2;
            }

            public bool ApproximatelyEquals(TriangleSignature other)
            {
                return (V0.ApproximatelyEquals(other.V0) && V1.ApproximatelyEquals(other.V1) && V2.ApproximatelyEquals(other.V2)) ||
                       (V0.ApproximatelyEquals(other.V1) && V1.ApproximatelyEquals(other.V2) && V2.ApproximatelyEquals(other.V0)) ||
                       (V0.ApproximatelyEquals(other.V2) && V1.ApproximatelyEquals(other.V0) && V2.ApproximatelyEquals(other.V1));
            }
        }

        static void ClassifyTriangles(Mesh mesh, SimplificationBox box, out List<TriangleSignature> outsideTriangles, out int insideTriangleCount)
        {
            var vertices = mesh.vertices;
            var normals = mesh.normals;
            var uvs = mesh.uv;
            var triangles = mesh.triangles;

            outsideTriangles = new List<TriangleSignature>();
            insideTriangleCount = 0;

            for (int i = 0; i < triangles.Length; i += 3)
            {
                int i0 = triangles[i];
                int i1 = triangles[i + 1];
                int i2 = triangles[i + 2];

                bool allInside = box.Contains(vertices[i0]) && box.Contains(vertices[i1]) && box.Contains(vertices[i2]);
                if (allInside)
                {
                    insideTriangleCount++;
                }
                else
                {
                    outsideTriangles.Add(new TriangleSignature(
                        new VertexSignature(vertices[i0], normals.Length > i0 ? normals[i0] : Vector3.zero, uvs.Length > i0 ? uvs[i0] : Vector2.zero),
                        new VertexSignature(vertices[i1], normals.Length > i1 ? normals[i1] : Vector3.zero, uvs.Length > i1 ? uvs[i1] : Vector2.zero),
                        new VertexSignature(vertices[i2], normals.Length > i2 ? normals[i2] : Vector3.zero, uvs.Length > i2 ? uvs[i2] : Vector2.zero)
                    ));
                }
            }
        }

        static int CountOpenPositionalEdges(Mesh mesh)
        {
            var vertices = mesh.vertices;
            var triangles = mesh.triangles;
            var edgeCounts = new Dictionary<(Vector3Int, Vector3Int), int>();

            for (int i = 0; i < triangles.Length; i += 3)
            {
                var p0 = Quantize(vertices[triangles[i]]);
                var p1 = Quantize(vertices[triangles[i + 1]]);
                var p2 = Quantize(vertices[triangles[i + 2]]);

                AddEdge(p0, p1);
                AddEdge(p1, p2);
                AddEdge(p2, p0);
            }

            int openCount = 0;
            foreach (var count in edgeCounts.Values)
            {
                if ((count & 1) != 0)
                {
                    openCount++;
                }
            }
            return openCount;

            void AddEdge(Vector3Int a, Vector3Int b)
            {
                if (a == b)
                {
                    return;
                }
                var key = Compare(a, b) <= 0 ? (a, b) : (b, a);
                edgeCounts[key] = edgeCounts.TryGetValue(key, out var c) ? c + 1 : 1;
            }

            static Vector3Int Quantize(Vector3 v) => Vector3Int.RoundToInt(v * 10000f);

            static int Compare(Vector3Int a, Vector3Int b)
            {
                int cx = a.x.CompareTo(b.x);
                if (cx != 0) return cx;
                int cy = a.y.CompareTo(b.y);
                return cy != 0 ? cy : a.z.CompareTo(b.z);
            }
        }
    }
}
