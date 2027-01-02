using System;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Meshia.MeshSimplification.Tests
{
    public class BlendShapeTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void SimplifyPreservesSmallShadingDeltas(bool useBarycentricInterpolation)
        {
            var source = new Mesh();
            var output = new Mesh();
            try
            {
                source.vertices = new[]
                {
                    Vector3.zero, Vector3.right, new Vector3(1f, 1f, 0f), Vector3.up,
                    new Vector3(0.5f, 0.5f, 0.1f),
                };
                source.triangles = new[] { 0, 1, 4, 1, 2, 4, 2, 3, 4, 3, 0, 4 };
                source.normals = Array.ConvertAll(source.vertices, _ => Vector3.forward);
                source.tangents = Array.ConvertAll(source.vertices, _ => new Vector4(1f, 0f, 0f, 1f));

                var vertexDeltas = new Vector3[source.vertexCount];
                var normalDelta = new Vector3(0.02f, 0f, 1f).normalized - Vector3.forward;
                var tangentDelta = new Vector3(1f, 0.03f, 0f).normalized - Vector3.right;
                for (int frame = 0; frame < 2; frame++)
                {
                    float scale = (frame + 1) * 0.5f;
                    source.AddBlendShapeFrame("Shading", 100f * scale, vertexDeltas,
                        Array.ConvertAll(vertexDeltas, _ => normalDelta * scale),
                        Array.ConvertAll(vertexDeltas, _ => tangentDelta * scale));
                }

                var options = MeshSimplifierOptions.Default;
                options.PreserveBorderEdges = true;
                options.UseBarycentricCoordinateInterpolation = useBarycentricInterpolation;
                var target = new MeshSimplificationTarget
                {
                    Kind = MeshSimplificationTargetKind.AbsoluteTriangleCount,
                    Value = 2,
                };
                MeshSimplifier.Simplify(source, target, options, output);

                Assert.That(output.triangles.Length, Is.EqualTo(6));
                Assert.That(output.vertexCount, Is.LessThan(source.vertexCount));
                Assert.That(output.blendShapeCount, Is.EqualTo(1));
                Assert.That(output.GetBlendShapeFrameCount(0), Is.EqualTo(2));
                var actualPositions = new Vector3[output.vertexCount];
                var actualNormals = new Vector3[output.vertexCount];
                var actualTangents = new Vector3[output.vertexCount];
                for (int frame = 0; frame < 2; frame++)
                {
                    float scale = (frame + 1) * 0.5f;
                    output.GetBlendShapeFrameVertices(0, frame, actualPositions, actualNormals, actualTangents);
                    for (int vertex = 0; vertex < output.vertexCount; vertex++)
                    {
                        Assert.That(Vector3.Distance(actualNormals[vertex], normalDelta * scale),
                            Is.LessThan(1e-5f), $"Normal delta: frame {frame}, vertex {vertex}");
                        Assert.That(Vector3.Distance(actualTangents[vertex], tangentDelta * scale),
                            Is.LessThan(1e-5f), $"Tangent delta: frame {frame}, vertex {vertex}");
                    }
                }
            }
            finally
            {
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(output);
            }
        }
    }
}
