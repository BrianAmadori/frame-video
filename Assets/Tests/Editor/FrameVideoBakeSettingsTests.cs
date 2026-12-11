using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoBakeSettingsTests
    {
        /// <summary>Importer fields that steer the import itself rather than describe the bake, which the frame video doesn't keep.</summary>
        static readonly string[] ImporterOnlyFields = { nameof(FrameVideoImporter.bakeApproved), nameof(FrameVideoImporter.wrapSettled) };

        static readonly FieldInfo[] SettingFields = typeof(FrameVideoBakeSettings).GetFields(BindingFlags.Public | BindingFlags.Instance);

        [Test]
        public void EverySetting_IsAFieldOfTheSameTypeOnTheImporterAndOnTheFrameVideo()
        {
            foreach (FieldInfo setting in SettingFields)
            {
                FieldInfo onImporter = typeof(FrameVideoImporter).GetField(setting.Name, BindingFlags.Public | BindingFlags.Instance);
                FieldInfo onVideo = typeof(FrameVideo).GetField(setting.Name, BindingFlags.Public | BindingFlags.Instance);

                Assert.IsNotNull(onImporter, $"FrameVideoImporter has no field {setting.Name}");
                Assert.IsNotNull(onVideo, $"FrameVideo has no field {setting.Name}");
                Assert.AreEqual(setting.FieldType, onImporter.FieldType, setting.Name);
                Assert.AreEqual(setting.FieldType, onVideo.FieldType, setting.Name);
            }
        }

        [Test]
        public void EveryImporterSetting_IsInTheSettings()
        {
            // A setting added to the importer and forgotten here would never reach the frame video, so the bake would use its default.
            HashSet<string> settings = new HashSet<string>();
            foreach (FieldInfo setting in SettingFields)
                settings.Add(setting.Name);

            foreach (FieldInfo field in typeof(FrameVideoImporter).GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (Array.IndexOf(ImporterOnlyFields, field.Name) >= 0)
                    continue;

                Assert.IsTrue(settings.Contains(field.Name), $"The importer's {field.Name} isn't in FrameVideoBakeSettings, so it never reaches the frame video.");
            }
        }

        [Test]
        public void ApplySettings_SetsEveryFieldOfTheFrameVideo()
        {
            FrameVideoBakeSettings settings = SampleSettings();
            FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();

            try
            {
                video.ApplySettings(settings);
                AssertHasSettings(settings, video);
            }
            finally
            {
                Object.DestroyImmediate(video);
            }
        }

        /// <summary>Settings whose every field differs from its default, so a field that isn't copied shows.</summary>
        internal static FrameVideoBakeSettings SampleSettings()
        {
            object boxed = new FrameVideoBakeSettings();
            foreach (FieldInfo setting in SettingFields)
                setting.SetValue(boxed, SampleValue(setting.FieldType));

            return (FrameVideoBakeSettings)boxed;
        }

        /// <summary>Sets every setting field of <paramref name="target"/>, an importer or a frame video, from <paramref name="settings"/>.</summary>
        internal static void SetFields(object target, FrameVideoBakeSettings settings)
        {
            foreach (FieldInfo setting in SettingFields)
                target.GetType().GetField(setting.Name).SetValue(target, setting.GetValue(settings));
        }

        /// <summary>Checks that <paramref name="target"/>, an importer or a frame video, holds every field of <paramref name="settings"/>.</summary>
        internal static void AssertHasSettings(FrameVideoBakeSettings settings, object target)
        {
            foreach (FieldInfo setting in SettingFields)
                Assert.AreEqual(setting.GetValue(settings), target.GetType().GetField(setting.Name).GetValue(target), setting.Name);
        }

        static object SampleValue(Type type)
        {
            if (type == typeof(int))
                return 7;

            if (type == typeof(float))
                return 7.5f;

            if (type == typeof(bool))
                return true;

            if (type == typeof(string))
                return "sample";

            if (type.IsEnum)
            {
                Array values = Enum.GetValues(type);
                return values.GetValue(values.Length - 1);
            }

            throw new NotSupportedException($"No sample value for a setting of type {type}.");
        }
    }
}
