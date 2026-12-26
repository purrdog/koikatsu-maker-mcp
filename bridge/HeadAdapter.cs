using System;
using System.Collections.Generic;
using KKAPI.Maker;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    internal static class HeadAdapter
    {
        internal sealed class Change
        {
            internal int Before, After;
        }

        internal static string AssetId(int id)
        {
            string source, guid;
            int original;
            return AssetCatalogAdapter.BuildPermanentAssetId(100, id, out source, out guid, out original);
        }

        internal static Change Prepare(ChaControl c, string assetId)
        {
            AssetCatalogAdapter.ResolvedAsset asset;
            string error;
            if (!AssetCatalogAdapter.TryResolveAssetId(c, assetId, out asset, out error)) throw new ArgumentException(error);
            if (asset.Category != 100 || AssetId(asset.LocalId) != assetId)
                throw new ArgumentException("Expected a permanent category 100 head_base asset_id.");
            if (asset.LocalId == c.fileFace.headId) throw new ArgumentException("Head base is already selected.");
            return new Change { Before = c.fileFace.headId, After = asset.LocalId };
        }

        internal static void Verify(ChaControl c, int id)
        {
            var face = c.rendFace as SkinnedMeshRenderer;
            if (c.fileFace.headId != id || c.objHead == null || c.infoHead == null || c.infoHead.Id != id ||
                face == null || face.sharedMesh == null || face.sharedMesh.vertexCount == 0)
                throw new InvalidOperationException("Head did not load: " + AssetId(id));
        }

        internal static void Write(ChaControl c, int id)
        {
            // Koikatsu calls ChangeHeadAsync(id, true, asyncFlags:false) on the Unity main thread.
            c.ChangeHead(id, true);
            Verify(c, id);
            var ui = MakerAPI.GetMakerBase();
            if (ui != null) ui.updateCvsFaceAll = ui.updateCvsFaceShapeAll = true;
        }

        internal static void Apply(ChaControl c, Change change, ref bool needsResync)
        {
            try { Write(c, change.After); }
            catch
            {
                try { Write(c, change.Before); }
                catch { needsResync = true; }
                throw;
            }
        }

        internal static void Describe(ChaControl c, List<KeyValuePair<string, object>> payload)
        {
            if (c.fileFace == null) return;
            MiniJson.Add(payload, "head_asset_id", AssetId(c.fileFace.headId));
            var face = c.rendFace as SkinnedMeshRenderer;
            if (face == null || face.sharedMesh == null) return;
            MiniJson.Add(payload, "head_vertices", face.sharedMesh.vertexCount);
            MiniJson.Add(payload, "head_channels", face.sharedMesh.blendShapeCount);
        }
    }
}
