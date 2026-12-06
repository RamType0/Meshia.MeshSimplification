#nullable enable
using Meshia.MeshSimplification.Editor;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace Meshia.MeshSimplification.Ndmf.Editor
{
    [CustomEditor(typeof(MeshiaBoxMeshSimplifier))]
    [CanEditMultipleObjects]
    public class MeshiaBoxMeshSimplifierEditor : UnityEditor.Editor
    {
        const string EditBoxUndoName = "Edit Simplification Box";
        const float InactiveButtonSizeFactor = 0.08f;
        const float InactiveButtonPickSizeMultiplier = 1.2f;

        static readonly Color ActiveBoxColor = Color.green;
        static readonly Color InactiveHandleColor = new(0f, 1f, 0f, 0.55f);
        static readonly Color InactiveWireframeColor = new(0f, 1f, 0f, 0.45f);
        static readonly Color InactiveButtonColor = new(0f, 1f, 0f, 0.7f);

        private readonly BoxBoundsHandle boxBoundsHandle = new();
        private int activeBoxIndex;

        public override VisualElement CreateInspectorGUI()
        {
            VisualElement root = new();

            var ndmfNotImportedWarning = new HelpBox(
                "This component has no effect without NDMF imported to the project.",
                HelpBoxMessageType.Warning
            );
#if ENABLE_NDMF
            ndmfNotImportedWarning.style.display = DisplayStyle.None;
#else
            ndmfNotImportedWarning.style.display = DisplayStyle.Flex;
#endif
            root.Add(ndmfNotImportedWarning);

            root.Add(new PropertyField { bindingPath = "target", label = "Target" });
            root.Add(new PropertyField { bindingPath = "options", label = "Options" });
            root.Add(new PropertyField { bindingPath = "simplificationBoxes", label = "Simplification Boxes" });

            var bakeMeshButtonContainer = new IMGUIContainer(() =>
            {
                if (targets.Length == 1)
                {
                    var boxSimplifier = (MeshiaBoxMeshSimplifier)target;
                    if (TryGetTargetMesh(boxSimplifier, out var targetMesh))
                    {
                        if (GUILayout.Button("Bake mesh"))
                        {
                            var absolutePath = EditorUtility.SaveFilePanel(
                                title: "Save baked mesh",
                                directory: "",
                                defaultName: $"{targetMesh.name}-Simplified.asset",
                                extension: "asset");

                            if (!string.IsNullOrEmpty(absolutePath))
                            {
                                Mesh simplifiedMesh = new();

                                EditorMeshSimplifier.Simplify(targetMesh, boxSimplifier.target, boxSimplifier.options, null, boxSimplifier.SimplificationBoxes, simplifiedMesh);

                                AssetDatabase.CreateAsset(simplifiedMesh, Path.Join("Assets/", Path.GetRelativePath(Application.dataPath, absolutePath)));
                            }
                        }
                    }
                }
            });
            root.Add(bakeMeshButtonContainer);

            root.Bind(serializedObject);
            return root;
        }

        private void OnSceneGUI()
        {
            if (target is not MeshiaBoxMeshSimplifier simplifier)
            {
                return;
            }

            var boxes = simplifier.SimplificationBoxes;
            if (boxes == null || boxes.Count == 0)
            {
                return;
            }

            activeBoxIndex = Mathf.Clamp(activeBoxIndex, 0, boxes.Count - 1);

            var prevMatrix = Handles.matrix;
            var prevColor = Handles.color;

            try
            {
                for (int i = 0; i < boxes.Count; i++)
                {
                    var box = boxes[i];
                    bool isActive = (i == activeBoxIndex);
                    Quaternion boxRot = Quaternion.Euler(box.Rotation);

                    Matrix4x4 boxMatrix = simplifier.transform.localToWorldMatrix * Matrix4x4.TRS(box.Center, boxRot, Vector3.one);
                    Handles.matrix = boxMatrix;
                    boxBoundsHandle.center = Vector3.zero;
                    boxBoundsHandle.size = box.Size;
                    boxBoundsHandle.handleColor = isActive ? ActiveBoxColor : InactiveHandleColor;
                    boxBoundsHandle.wireframeColor = isActive ? ActiveBoxColor : InactiveWireframeColor;

                    EditorGUI.BeginChangeCheck();
                    boxBoundsHandle.DrawHandle();
                    if (EditorGUI.EndChangeCheck())
                    {
                        activeBoxIndex = i;
                        Undo.RecordObject(simplifier, EditBoxUndoName);
                        box.Center += boxRot * boxBoundsHandle.center;
                        Vector3 s = boxBoundsHandle.size;
                        box.Size = new Vector3(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z));
                        boxes[i] = box;
                        CommitBoxEdit(simplifier);
                    }

                    Handles.matrix = simplifier.transform.localToWorldMatrix;
                    if (!isActive)
                    {
                        Handles.color = InactiveButtonColor;
                        float buttonSize = HandleUtility.GetHandleSize(box.Center) * InactiveButtonSizeFactor;
                        if (Handles.Button(box.Center, Quaternion.identity, buttonSize, buttonSize * InactiveButtonPickSizeMultiplier, Handles.SphereHandleCap))
                        {
                            activeBoxIndex = i;
                            Repaint();
                        }
                        continue;
                    }

                    if (Tools.current == Tool.Move)
                    {
                        Quaternion moveRot = Tools.pivotRotation == PivotRotation.Local ? boxRot : Quaternion.identity;
                        EditorGUI.BeginChangeCheck();
                        Vector3 newCenter = Handles.PositionHandle(box.Center, moveRot);
                        if (EditorGUI.EndChangeCheck())
                        {
                            Undo.RecordObject(simplifier, EditBoxUndoName);
                            box.Center = newCenter;
                            boxes[i] = box;
                            CommitBoxEdit(simplifier);
                        }
                    }
                    else if (Tools.current == Tool.Rotate)
                    {
                        EditorGUI.BeginChangeCheck();
                        Quaternion newRot = Handles.RotationHandle(boxRot, box.Center);
                        if (EditorGUI.EndChangeCheck())
                        {
                            Undo.RecordObject(simplifier, EditBoxUndoName);
                            box.Rotation = newRot.eulerAngles;
                            boxes[i] = box;
                            CommitBoxEdit(simplifier);
                        }
                    }
                }
            }
            finally
            {
                Handles.matrix = prevMatrix;
                Handles.color = prevColor;
            }
        }

        private void CommitBoxEdit(MeshiaBoxMeshSimplifier simplifier)
        {
            EditorUtility.SetDirty(simplifier);
            PrefabUtility.RecordPrefabInstancePropertyModifications(simplifier);
            serializedObject.Update();
        }

        private static bool TryGetTargetMesh(MeshiaBoxMeshSimplifier boxSimplifier, [NotNullWhen(true)] out Mesh? targetMesh)
        {
            targetMesh = null;
            if (boxSimplifier.TryGetComponent<MeshFilter>(out var meshFilter))
            {
                targetMesh = meshFilter.sharedMesh;
                if (targetMesh != null)
                {
                    return true;
                }
            }
            if (boxSimplifier.TryGetComponent<SkinnedMeshRenderer>(out var skinnedMeshRenderer))
            {
                targetMesh = skinnedMeshRenderer.sharedMesh;
                if (targetMesh != null)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
