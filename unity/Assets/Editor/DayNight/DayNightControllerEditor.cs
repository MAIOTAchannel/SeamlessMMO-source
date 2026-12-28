using UnityEditor;
using UnityEngine;

[CustomEditor(typeof(DayNightController))]
public sealed class DayNightControllerEditor : Editor
{
    public override void OnInspectorGUI()
    {
        DrawDefaultInspector();
        DayNightController controller = (DayNightController)target;

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Preview Controls", EditorStyles.boldLabel);
        EditorGUILayout.LabelField("UTC hour", controller.CurrentUtcHour.ToString("0.00"));
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("Apply Preview"))
            {
                Undo.RecordObject(controller, "Apply DayNight preview");
                controller.ApplyPreview();
                EditorUtility.SetDirty(controller);
            }

            if (GUILayout.Button("Stop Preview"))
            {
                Undo.RecordObject(controller, "Stop DayNight preview");
                controller.StopPreview();
                EditorUtility.SetDirty(controller);
            }
        }

        if (controller.IsPreviewEnabled)
            EditorGUILayout.HelpBox("Preview is active. Saving this scene stops it and restores the original environment.", MessageType.Info);
    }
}
