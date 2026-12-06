#nullable enable
using System.Collections.Generic;
using UnityEngine;

namespace Meshia.MeshSimplification.Ndmf
{
    [AddComponentMenu("Meshia Mesh Simplification/Meshia Box Mesh Simplifier")]
    [DisallowMultipleComponent]
    public class MeshiaBoxMeshSimplifier : MeshiaMeshSimplifier
    {
        [SerializeField]
        List<SimplificationBox> simplificationBoxes = new();

        public List<SimplificationBox> SimplificationBoxes => simplificationBoxes;

        internal override IReadOnlyList<SimplificationBox>? GetSimplificationBoxes() => simplificationBoxes;

#if UNITY_EDITOR
        static readonly Color BoxGizmoFillColor = new(0f, 1f, 0f, 0.08f);
        static readonly Color BoxGizmoWireColor = Color.green;

        void OnDrawGizmosSelected()
        {
            if (simplificationBoxes == null || simplificationBoxes.Count == 0)
            {
                return;
            }

            var prevMatrix = Gizmos.matrix;
            var prevColor = Gizmos.color;

            foreach (var box in simplificationBoxes)
            {
                if (box.Size == Vector3.zero)
                {
                    continue;
                }

                Gizmos.matrix = transform.localToWorldMatrix * Matrix4x4.TRS(box.Center, Quaternion.Euler(box.Rotation), Vector3.one);
                Gizmos.color = BoxGizmoFillColor;
                Gizmos.DrawCube(Vector3.zero, box.Size);
                Gizmos.color = BoxGizmoWireColor;
                Gizmos.DrawWireCube(Vector3.zero, box.Size);
            }

            Gizmos.matrix = prevMatrix;
            Gizmos.color = prevColor;
        }
#endif
    }
}
