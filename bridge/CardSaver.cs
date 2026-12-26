using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ChaCustom;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    /// <summary>
    /// Saves the active Maker character to a brand-new isolated PNG card under
    /// UserData/chara/{female|male}/_maker_mcp/ using FileMode.CreateNew (never overwrites).
    /// Calls ChaFileControl.SaveCharaFile(Stream, true) so ChaFile.SaveFile and all
    /// ExtensibleSaveFormat / KKAPI / Sideloader / plugin hooks execute identically to UI save.
    /// </summary>
    internal static class CardSaver
    {
        public const string IsolatedSubfolder = "_maker_mcp";
        private static readonly Regex SafeCardNamePattern = new Regex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$");
        private static readonly byte[] PngMagic = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        private static readonly PropertyInfo CharaFileNameProp =
            typeof(ChaFile).GetProperty("charaFileName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        public static List<KeyValuePair<string, object>> SaveNewCard(
            ChaControl chaCtrl,
            CustomBase customBase,
            string rawCardName,
            bool refreshPhotos,
            out bool needsResync,
            out string savedPath)
        {
            needsResync = false;
            if (chaCtrl == null || chaCtrl.chaFile == null)
            {
                throw new InvalidOperationException("Character or ChaFile is null.");
            }

            string fileName = NormalizeAndValidateFileName(rawCardName);

            string userDataPath = UserData.Path;
            if (string.IsNullOrEmpty(userDataPath))
            {
                throw new InvalidOperationException("UserData.Path is unavailable; cannot isolate save directory.");
            }

            string sexDir = chaCtrl.sex == 0 ? "male" : "female";
            string charaRoot = Path.GetFullPath(Path.Combine(userDataPath, "chara"));
            string isolatedDir = Path.GetFullPath(Path.Combine(Path.Combine(charaRoot, sexDir), IsolatedSubfolder));
            string fullPath = Path.GetFullPath(Path.Combine(isolatedDir, fileName));

            // Defense in depth: ensure resolved target stays strictly inside isolatedDir.
            string dirPrefix = isolatedDir.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? isolatedDir
                : isolatedDir + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Resolved card path escaped isolated output directory.");
            }

            if (File.Exists(fullPath))
            {
                throw new CardExistsException("Target card already exists: " + fileName);
            }

            Directory.CreateDirectory(isolatedDir);

            ChaFileControl chaFile = chaCtrl.chaFile;
            byte[] savedPngData = chaFile.pngData;
            byte[] savedFacePngData = chaFile.facePngData;
            string savedCharaFileName = chaFile.charaFileName;

            bool coordinateSynced = false;
            bool refreshedPhotos = false;
            bool createdFile = false;

            try
            {
                // Ensure current coordinate edits are synced into chaFile.coordinate[] before save.
                if (chaCtrl.fileStatus != null && chaCtrl.nowCoordinate != null && chaFile.coordinate != null)
                {
                    int coordIdx = chaCtrl.fileStatus.coordinateType;
                    if (coordIdx >= 0 && coordIdx < chaFile.coordinate.Length &&
                        !ReferenceEquals(chaCtrl.nowCoordinate, chaFile.coordinate[coordIdx]))
                    {
                        chaCtrl.AssignCoordinate((ChaFileDefine.CoordinateType)coordIdx);
                        coordinateSynced = true;
                    }
                }

                // Ensure valid PNG card photo (252x352) and face photo (240x320).
                bool needCardPhoto = refreshPhotos || !HasValidPng(chaFile.pngData);
                bool needFacePhoto = refreshPhotos || !HasValidPng(chaFile.facePngData);
                if (needCardPhoto || needFacePhoto)
                {
                    Vector3 camPos;
                    Vector3 camFwd;
                    float fov;
                    Bounds b;
                    if (needCardPhoto)
                    {
                        chaFile.pngData = PreviewRenderer.RenderPngBytes(
                            chaCtrl, customBase, "body", 0f, 252, 352,
                            out camPos, out camFwd, out fov, out b);
                    }
                    if (needFacePhoto)
                    {
                        chaFile.facePngData = PreviewRenderer.RenderPngBytes(
                            chaCtrl, customBase, "face", 0f, 240, 320,
                            out camPos, out camFwd, out fov, out b);
                    }
                    refreshedPhotos = true;
                }

                SetCharaFileName(chaFile, fileName);

                // Atomic OS-level non-overwrite reservation via FileMode.CreateNew.
                bool saveOk;
                using (var fs = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    createdFile = true;
                    saveOk = chaFile.SaveCharaFile(fs, true);
                }

                if (!saveOk)
                {
                    throw new InvalidOperationException("ChaFileControl.SaveCharaFile returned false.");
                }
            }
            catch (IOException ioEx)
            {
                // Distinguish collision (file appeared concurrently) vs write failure.
                if (!createdFile && File.Exists(fullPath))
                {
                    RestoreChaFileMetadata(chaFile, savedPngData, savedFacePngData, savedCharaFileName);
                    throw new CardExistsException("Target card already exists: " + fileName);
                }

                CleanupFailedSave(fullPath, createdFile, chaFile, savedPngData, savedFacePngData, savedCharaFileName, out needsResync);
                throw new InvalidOperationException("IO error while saving new card: " + ioEx.Message, ioEx);
            }
            catch (Exception)
            {
                CleanupFailedSave(fullPath, createdFile, chaFile, savedPngData, savedFacePngData, savedCharaFileName, out needsResync);
                throw;
            }

            // Post-save verification: file exists, non-empty, starts with PNG magic, compute SHA-256.
            byte[] written = File.ReadAllBytes(fullPath);
            if (!HasValidPng(written))
            {
                needsResync = true;
                throw new InvalidOperationException("Saved card file does not have a valid PNG header.");
            }

            savedPath = fullPath;
            string sha256 = ComputeSha256Hex(written);
            string relativePath = "chara/" + sexDir + "/" + IsolatedSubfolder + "/" + fileName;

            var result = MiniJson.NewObject();
            MiniJson.Add(result, "saved_file_name", fileName);
            MiniJson.Add(result, "relative_path", relativePath);
            MiniJson.Add(result, "byte_size", written.Length);
            MiniJson.Add(result, "sha256", sha256);
            MiniJson.Add(result, "png_data_bytes", chaFile.pngData != null ? chaFile.pngData.Length : 0);
            MiniJson.Add(result, "face_png_data_bytes", chaFile.facePngData != null ? chaFile.facePngData.Length : 0);
            MiniJson.Add(result, "refreshed_photos", refreshedPhotos);
            MiniJson.Add(result, "coordinate_synced", coordinateSynced);
            return result;
        }

        private static string NormalizeAndValidateFileName(string rawCardName)
        {
            if (string.IsNullOrEmpty(rawCardName))
            {
                throw new ArgumentException("card_name is required.");
            }
            string name = rawCardName.Trim();
            if (name.Contains("..") || name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0 || name.IndexOf(':') >= 0)
            {
                throw new ArgumentException("card_name must be a plain filename without path separators.");
            }
            if (!SafeCardNamePattern.IsMatch(name))
            {
                throw new ArgumentException("card_name must match ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$.");
            }
            if (!name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                name = name + ".png";
            }
            return name;
        }

        private static bool HasValidPng(byte[] data)
        {
            if (data == null || data.Length < PngMagic.Length) return false;
            for (int i = 0; i < PngMagic.Length; i++)
            {
                if (data[i] != PngMagic[i]) return false;
            }
            return true;
        }

        private static void SetCharaFileName(ChaFile chaFile, string name)
        {
            if (chaFile == null || CharaFileNameProp == null) return;
            MethodInfo setter = CharaFileNameProp.GetSetMethod(true);
            if (setter != null)
            {
                setter.Invoke(chaFile, new object[] { name });
            }
        }

        private static void RestoreChaFileMetadata(
            ChaFileControl chaFile,
            byte[] pngData,
            byte[] facePngData,
            string charaFileName)
        {
            chaFile.pngData = pngData;
            chaFile.facePngData = facePngData;
            SetCharaFileName(chaFile, charaFileName);
        }

        private static void CleanupFailedSave(
            string fullPath,
            bool createdFile,
            ChaFileControl chaFile,
            byte[] savedPngData,
            byte[] savedFacePngData,
            string savedCharaFileName,
            out bool needsResync)
        {
            needsResync = false;
            try
            {
                RestoreChaFileMetadata(chaFile, savedPngData, savedFacePngData, savedCharaFileName);
            }
            catch
            {
                needsResync = true;
            }

            if (createdFile)
            {
                try
                {
                    if (File.Exists(fullPath)) File.Delete(fullPath);
                }
                catch
                {
                    needsResync = true;
                }
            }
        }

        private static string ComputeSha256Hex(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                }
                return sb.ToString();
            }
        }
    }

    internal sealed class CardExistsException : Exception
    {
        public CardExistsException(string message) : base(message) { }
    }
}
