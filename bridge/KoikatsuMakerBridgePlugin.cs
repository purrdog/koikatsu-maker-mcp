using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BepInEx;
using ChaCustom;
using KKAPI.Maker;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInProcess("Koikatu")]
    [BepInDependency("marco.kkapi", BepInDependency.DependencyFlags.HardDependency)]
    public sealed class KoikatsuMakerBridgePlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "koikatsu.maker.mcp.bridge";
        public const string PluginName = "Koikatsu Maker Bridge";
        public const string PluginVersion = "0.14.1";
        private const int ProtocolVersion = 1;
        private const string BridgeMode = "k10_studio";

        private const string EnvSessionDir = "KOIKATSU_MAKER_MCP_SESSION_DIR";
        private const string EnvSessionId = "KOIKATSU_MAKER_MCP_SESSION_ID";
        private static readonly Regex SessionIdPattern = new Regex("^[0-9a-fA-F]{16,64}$");

        private bool _active;
        private bool _bridgeWritten;
        private string _sessionDir;
        private string _sessionId;
        private string _requestPath;
        private string _responsePath;
        private string _bridgeInfoPath;
        private string _capturesDir;
        private string _inputsDir;
        private int _pid;
        private bool _requestInFlight;

        private sealed class EditJournalEntry
        {
            public string EditId;
            public int Sequence;
            public MaterialEditorAdapter.ShaderEdit ShaderEdit;
            public string Kind; // "shape", "bone", "overlay", "accessory", "clothes_overlay", "material"
            public List<ShapeEditor.ShapeEdit> ShapeSnapshots;
            public HeadAdapter.Change HeadChange;
            public List<HairAdapter.Change> HairChanges;
            public List<FaceDetailAdapter.Change> FaceChanges;
            public List<ClothesAdapter.Change> ClothesChanges;
            public List<AbmxAdapter.ModifierSnapshot> BoneSnapshots;
            public List<SkinOverlayAdapter.OverlaySlotSnapshot> OverlaySnapshots;
            public List<AccessoryAdapter.SlotSnapshot> AccessorySnapshots;
            public KitbashAdapter.Edit Kitbash;
            public ClothesOverlayAdapter.ClothesOverlaySnapshot ClothesOverlaySnapshot;
            public List<MaterialEditorAdapter.MaterialEditSnapshot> MaterialSnapshots;
        }

        private readonly Dictionary<string, EditJournalEntry> _editJournal =
            new Dictionary<string, EditJournalEntry>(StringComparer.Ordinal);
        private int _editSeq;

        private string _activeHandle;
        private string _revision;
        private int _makerGeneration;
        private int _revisionSequence;
        private string _lastFingerprint;
        private string _lastHandleReason = "init";
        private int _trackedChaInstanceId;
        private ChaFileControl _trackedChaFile;
        private bool _eventsHooked;
        private bool _needsResync;

        private void Awake()
        {
            string procName = string.Empty;
            try
            {
                Process proc = Process.GetCurrentProcess();
                _pid = proc.Id;
                procName = proc.ProcessName ?? string.Empty;
            }
            catch
            {
                _pid = 0;
            }

            if (!string.Equals(procName, "Koikatu", StringComparison.OrdinalIgnoreCase))
            {
                Logger.LogInfo("Dormant: process '" + procName + "' is not Koikatu.");
                return;
            }

            string sessionDir = Environment.GetEnvironmentVariable(EnvSessionDir);
            string sessionId = Environment.GetEnvironmentVariable(EnvSessionId);
            if (string.IsNullOrEmpty(sessionDir) || string.IsNullOrEmpty(sessionId))
            {
                Logger.LogInfo("Dormant: opt-in session env vars not set (" + EnvSessionDir + " / " + EnvSessionId + ").");
                return;
            }

            sessionDir = sessionDir.Trim();
            sessionId = sessionId.Trim();
            if (!SessionIdPattern.IsMatch(sessionId))
            {
                Logger.LogWarning("Dormant: invalid " + EnvSessionId + " format.");
                return;
            }

            if (!Directory.Exists(sessionDir))
            {
                Logger.LogWarning("Dormant: session directory does not exist: " + sessionDir);
                return;
            }

            _sessionDir = Path.GetFullPath(sessionDir);
            _sessionId = sessionId;
            _requestPath = Path.Combine(_sessionDir, "request.json");
            _responsePath = Path.Combine(_sessionDir, "response.json");
            _bridgeInfoPath = Path.Combine(_sessionDir, "bridge.json");
            _capturesDir = Path.Combine(_sessionDir, "captures");
            _inputsDir = Path.Combine(_sessionDir, "inputs");

            HookMakerEvents();
            _active = true;
            Logger.LogInfo("Active (K1 read-only). Session=" + _sessionId.Substring(0, 8) + "... Dir=" + _sessionDir);
        }

        private void Start()
        {
            if (!_active || _bridgeWritten) return;
            WriteBridgeDescriptor();
            _bridgeWritten = true;
        }

        private void OnDestroy()
        {
            UnhookMakerEvents();
            ClearEditJournal();
            CleanupBridgeDescriptor();
        }

        private void OnApplicationQuit()
        {
            CleanupBridgeDescriptor();
        }

        private void HookMakerEvents()
        {
            if (_eventsHooked) return;
            MakerAPI.MakerFinishedLoading += OnMakerFinishedLoading;
            MakerAPI.MakerExiting += OnMakerExiting;
#pragma warning disable 618
            MakerAPI.ChaFileLoaded += OnChaFileLoaded;
#pragma warning restore 618
            MakerAPI.ReloadCustomInterface += OnReloadCustomInterface;
            _eventsHooked = true;
        }

        private void UnhookMakerEvents()
        {
            if (!_eventsHooked) return;
            MakerAPI.MakerFinishedLoading -= OnMakerFinishedLoading;
            MakerAPI.MakerExiting -= OnMakerExiting;
#pragma warning disable 618
            MakerAPI.ChaFileLoaded -= OnChaFileLoaded;
#pragma warning restore 618
            MakerAPI.ReloadCustomInterface -= OnReloadCustomInterface;
            _eventsHooked = false;
        }

        private void OnMakerFinishedLoading(object sender, EventArgs e)
        {
            RotateHandle("maker_finished_loading");
        }

        private void OnMakerExiting(object sender, EventArgs e)
        {
            InvalidateHandle("maker_exiting");
        }

        private void OnChaFileLoaded(object sender, ChaFileLoadedEventArgs e)
        {
            RotateHandle("cha_file_loaded");
        }

        private void OnReloadCustomInterface(object sender, EventArgs e)
        {
            if (_activeHandle != null)
            {
                _lastFingerprint = null; // Force revision refresh on next state sync.
            }
        }

        private void Update()
        {
            if (!_active) return;

            if (!_bridgeWritten)
            {
                WriteBridgeDescriptor();
                _bridgeWritten = true;
            }

            SyncMakerState();

            if (_requestInFlight) return;
            if (!File.Exists(_requestPath)) return;

            string rawRequest;
            try
            {
                rawRequest = File.ReadAllText(_requestPath, Encoding.UTF8);
                File.Delete(_requestPath);
            }
            catch (IOException)
            {
                // Request file may still be mid-replace on Windows; retry next frame.
                return;
            }
            catch (Exception ex)
            {
                Logger.LogError("Failed reading request.json: " + ex);
                return;
            }

            StartCoroutine(ProcessRequestCoroutine(rawRequest));
        }

        private IEnumerator ProcessRequestCoroutine(string rawRequest)
        {
            _requestInFlight = true;
            List<KeyValuePair<string, object>> response = null;
            string requestId = string.Empty;
            try
            {
                Dictionary<string, object> req = null;
                string op = string.Empty;
                try
                {
                    req = MiniJson.DeserializeObject(rawRequest);
                    requestId = MiniJson.GetString(req, "request_id", string.Empty);
                    string reqSessionId = MiniJson.GetString(req, "session_id", string.Empty);
                    op = MiniJson.GetString(req, "op", string.Empty);

                    if (string.IsNullOrEmpty(requestId))
                    {
                        response = BuildErrorResponse(requestId, "invalid_request", "Missing request_id.");
                    }
                    else if (!string.Equals(reqSessionId, _sessionId, StringComparison.Ordinal))
                    {
                        response = BuildErrorResponse(requestId, "session_mismatch", "Session ID does not match active bridge.");
                    }
                    else
                    {
                        SyncMakerState();
                    }
                }
                catch (Exception ex)
                {
                    response = BuildErrorResponse(requestId, "internal_error", ex.GetType().Name + ": " + ex.Message);
                }

                if (response == null)
                {
                    if (op == "bone_edit")
                    {
                        List<AbmxAdapter.ModifierSnapshot> boneSnaps = null;
                        string editId = null;
                        string oldRev = _revision;
                        ChaControl chaCtrl = null;
                        try
                        {
                            response = TryStartBoneEdit(requestId, req, out chaCtrl, out boneSnaps, out editId);
                        }
                        catch (Exception ex)
                        {
                            response = BuildErrorResponse(requestId, "internal_error", ex.GetType().Name + ": " + ex.Message);
                        }

                        if (response == null)
                        {
                            // Wait one frame so Unity LateUpdate / KKABMX applies bone transforms before re-read.
                            yield return null;
                            try
                            {
                                response = FinishBoneEdit(requestId, chaCtrl, oldRev, editId, boneSnaps);
                            }
                            catch (Exception ex)
                            {
                                response = BuildErrorResponse(requestId, "internal_error", ex.GetType().Name + ": " + ex.Message);
                            }
                        }
                    }
                    else if (op == "revert_edit")
                    {
                        ChaControl chaCtrl = null;
                        EditJournalEntry entry = null;
                        string oldRev = _revision;
                        try
                        {
                            response = TryStartRevertEdit(requestId, req, out chaCtrl, out entry);
                        }
                        catch (Exception ex)
                        {
                            response = BuildErrorResponse(requestId, "internal_error", ex.GetType().Name + ": " + ex.Message);
                        }

                        if (response == null)
                        {
                            yield return null;
                            try
                            {
                                response = FinishRevertEdit(requestId, chaCtrl, oldRev, entry);
                            }
                            catch (Exception ex)
                            {
                                response = BuildErrorResponse(requestId, "internal_error", ex.GetType().Name + ": " + ex.Message);
                            }
                        }
                    }
                    else if (op == "accessory_add" || op == "accessory_duplicate" || op == "accessory_transform" || op == "accessory_remove")
                    {
                        ChaControl chaCtrl = null;
                        List<int> affectedSlots = null;
                        int addedSlots = 0;
                        string editId = null;
                        string oldRev = _revision;
                        try
                        {
                            response = TryStartAccessoryOp(requestId, op, req, out chaCtrl, out affectedSlots, out addedSlots, out editId);
                        }
                        catch (Exception ex)
                        {
                            response = BuildErrorResponse(requestId, "internal_error", ex.GetType().Name + ": " + ex.Message);
                        }

                        if (response == null)
                        {
                            // Wait 1 frame (and until MoreAccessories.AddInProgress clears) so transforms/UI settle.
                            yield return null;
                            int guard = 0;
                            while (AccessoryAdapter.IsMoreAccessoriesAddInProgress() && guard < 60)
                            {
                                guard++;
                                yield return null;
                            }
                            try
                            {
                                response = FinishAccessoryOp(requestId, op, chaCtrl, oldRev, editId, affectedSlots, addedSlots);
                            }
                            catch (Exception ex)
                            {
                                response = BuildErrorResponse(requestId, "internal_error", ex.GetType().Name + ": " + ex.Message);
                            }
                        }
                    }
                    else if (op == "render_preview")
                    {
                        ChaControl chaCtrl = null;
                        StudioOptions opts = null;
                        StudioCapture.StudioScope scope = null;
                        try
                        {
                            response = TryStartRenderPreview(requestId, req, out chaCtrl, out opts);
                            if (response == null && opts.Expression != "keep")
                            {
                                scope = new StudioCapture.StudioScope(chaCtrl);
                                scope.ApplyExpression(opts);
                            }
                        }
                        catch (Exception ex)
                        {
                            if (scope != null) { scope.Dispose(); scope = null; }
                            response = BuildErrorResponse(requestId, "internal_error", ex.GetType().Name + ": " + ex.Message);
                        }

                        if (response == null)
                        {
                            if (scope != null)
                            {
                                // Wait until EndOfFrame so FaceBlendShape.LateUpdate and Unity SkinnedMeshRenderer blendshape skinning flush.
                                yield return new WaitForEndOfFrame();
                            }
                            try
                            {
                                response = FinishRenderPreview(requestId, chaCtrl, opts, scope);
                            }
                            catch (ArgumentException argEx)
                            {
                                response = BuildErrorResponse(requestId, "invalid_request", argEx.Message);
                            }
                            catch (Exception ex)
                            {
                                response = BuildErrorResponse(requestId, "internal_error", ex.GetType().Name + ": " + ex.Message);
                            }
                            finally
                            {
                                if (scope != null) scope.Dispose();
                            }
                        }
                    }
                    else if (op == "coordinate_set")
                    {
                        ChaControl chaCtrl = null;
                        int prevCoord = 0;
                        int newCoord = 0;
                        string oldRev = _revision;
                        try
                        {
                            response = TryStartCoordinateSet(requestId, req, out chaCtrl, out prevCoord, out newCoord);
                        }
                        catch (Exception ex)
                        {
                            response = BuildErrorResponse(requestId, "internal_error", ex.GetType().Name + ": " + ex.Message);
                        }

                        if (response == null)
                        {
                            yield return null;
                            yield return null;
                            try
                            {
                                response = FinishCoordinateSet(requestId, chaCtrl, oldRev, prevCoord, newCoord);
                            }
                            catch (Exception ex)
                            {
                                response = BuildErrorResponse(requestId, "internal_error", ex.GetType().Name + ": " + ex.Message);
                            }
                        }
                    }
                    else
                    {
                        try
                        {
                            response = DispatchSyncOp(requestId, op, req);
                        }
                        catch (Exception ex)
                        {
                            response = BuildErrorResponse(requestId, "internal_error", ex.GetType().Name + ": " + ex.Message);
                        }
                    }
                }
            }
            finally
            {
                if (response != null)
                {
                    try
                    {
                        AtomicWriteUtf8(_responsePath, MiniJson.Serialize(response));
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError("Failed writing response.json: " + ex);
                    }
                }
                _requestInFlight = false;
            }
        }

        private List<KeyValuePair<string, object>> DispatchSyncOp(string requestId, string op, Dictionary<string, object> req)
        {
            switch (op)
            {
                case "maker_status":
                    return BuildOkResponse(requestId, BuildMakerStatusPayload());

                case "character_state":
                    return HandleCharacterState(requestId, req);

                case "render_preview":
                    return HandleRenderPreview(requestId, req);

                case "accessory_snap_plan":
                    return HandleSnapPlan(requestId, req);

                case KitbashAdapter.Create:
                case KitbashAdapter.Move:
                case KitbashAdapter.Hair:
                    return HandleAppearanceSet(requestId, req, op);

                case "head_set":
                    return HandleAppearanceSet(requestId, req, "head_base");

                case "hair_set":
                    return HandleAppearanceSet(requestId, req, "hair");

                case "clothes_set":
                    return HandleAppearanceSet(requestId, req, "clothes");

                case "face_detail_set":
                    return HandleAppearanceSet(requestId, req, "face_detail");

                case "shape_set":
                    return HandleShapeSet(requestId, req);

                case "card_save_new":
                    return HandleCardSaveNew(requestId, req);

                case "bone_list":
                    return HandleBoneList(requestId, req);

                case "overlay_set":
                    return HandleOverlaySet(requestId, req);

                case "asset_search":
                    return HandleAssetSearch(requestId, req);

                case "asset_preview":
                    return HandleAssetPreview(requestId, req);

                case "clothes_uv_export":
                    return HandleClothesUvExport(requestId, req);

                case "clothes_overlay_set":
                    return HandleClothesOverlaySet(requestId, req);

                case "material_list":
                    return HandleMaterialList(requestId, req);

                case "accessory_shader_set":
                    return HandleMaterialSet(requestId, req, true);

                case "material_set":
                    return HandleMaterialSet(requestId, req);

                default:
                    return BuildErrorResponse(
                        requestId,
                        "unsupported_operation",
                        "Operation '" + op + "' is not supported in " + BridgeMode + " bridge.");
            }
        }

        private List<KeyValuePair<string, object>> HandleCharacterState(string requestId, Dictionary<string, object> req)
        {
            ChaControl chaCtrl;
            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }

            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (!string.IsNullOrEmpty(requestedHandle) &&
                !string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(
                    requestId,
                    "stale_handle",
                    "Character handle is no longer valid (reason: " + _lastHandleReason + "). Call maker_status or character_state without a stale handle.");
            }

            // Explicit full state read without a stale handle clears needs_resync after refreshing live values.
            _needsResync = false;
            return BuildOkResponse(requestId, BuildCharacterStatePayload(chaCtrl));
        }

        private List<KeyValuePair<string, object>> HandleSnapPlan(string requestId, Dictionary<string, object> req)
        {
            ChaControl c;
            string reason;
            if (_needsResync) return BuildErrorResponse(requestId, "needs_resync", "Read character_state first.");
            if (!TryGetReadyCharacter(out c, out reason)) return BuildErrorResponse(requestId, "not_ready", reason);
            if (MiniJson.GetString(req, "character_handle", null) != _activeHandle)
                return BuildErrorResponse(requestId, "stale_handle", "Character changed.");
            if (MiniJson.GetString(req, "revision", null) != _revision)
                return BuildErrorResponse(requestId, "stale_revision", "Read character_state before snapping.");
            try
            {
                var plan = SurfaceSnap.Plan(c, req);
                MiniJson.Add(plan, "character_handle", _activeHandle);
                MiniJson.Add(plan, "revision", _revision);
                return BuildOkResponse(requestId, plan);
            }
            catch (ArgumentException ex) { return BuildErrorResponse(requestId, "invalid_request", ex.Message); }
            catch (Exception ex) { return BuildErrorResponse(requestId, "snap_failed", ex.Message); }
        }

        private List<KeyValuePair<string, object>> HandleAppearanceSet(string requestId, Dictionary<string, object> req, string kind)
        {
            if (_needsResync) return BuildErrorResponse(requestId, "needs_resync", "Bridge state is locked (needs_resync).");
            ChaControl chaCtrl;
            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }
            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (string.IsNullOrEmpty(requestedHandle) || !string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_handle", "Character handle is no longer valid.");
            }
            string requestedRev = MiniJson.GetString(req, "revision", null);
            if (string.IsNullOrEmpty(requestedRev) || !string.Equals(requestedRev, _revision, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_revision", "Revision is stale. Read character_state again.");
            }

            object raw;
            var entry = new EditJournalEntry { Kind = kind };
            req.TryGetValue("edits", out raw);
            try
            {
                if (kind == KitbashAdapter.Create || kind == KitbashAdapter.Move || kind == KitbashAdapter.Hair)
                    entry.Kitbash = KitbashAdapter.Prepare(chaCtrl, kind, req);
                else if (kind == "clothes") entry.ClothesChanges = ClothesAdapter.Prepare(chaCtrl, raw as List<object>);
                else if (kind == "face_detail") entry.FaceChanges = FaceDetailAdapter.Prepare(chaCtrl, raw as Dictionary<string, object>);
                else if (kind == "head_base") entry.HeadChange = HeadAdapter.Prepare(chaCtrl, MiniJson.GetString(req, "asset_id", null));
                else entry.HairChanges = HairAdapter.Prepare(chaCtrl, raw as List<object>);
            }
            catch (ArgumentException ex) { return BuildErrorResponse(requestId, "invalid_request", ex.Message); }
            try
            {
                if (entry.Kitbash != null) KitbashAdapter.Apply(chaCtrl, entry.Kitbash, ref _needsResync);
                else if (kind == "clothes") ClothesAdapter.Apply(chaCtrl, entry.ClothesChanges, ref _needsResync);
                else if (kind == "face_detail") FaceDetailAdapter.Apply(chaCtrl, entry.FaceChanges, ref _needsResync);
                else if (entry.HeadChange != null) HeadAdapter.Apply(chaCtrl, entry.HeadChange, ref _needsResync);
                else HairAdapter.Apply(chaCtrl, entry.HairChanges, ref _needsResync);
            }
            catch (Exception ex)
            {
                SyncMakerState();
                return BuildErrorResponse(requestId, _needsResync ? "needs_resync" : "edit_failed", ex.Message);
            }
            SyncMakerState();
            string editId = RegisterJournalEntry(entry);
            var payload = MiniJson.NewObject();
            MiniJson.Add(payload, "edit_id", editId);
            MiniJson.Add(payload, "character_handle", _activeHandle);
            MiniJson.Add(payload, "revision", _revision);
            if (entry.Kitbash != null)
            {
                MiniJson.Add(payload, "kitbash", KitbashAdapter.Describe(chaCtrl));
                var affected = new List<object>();
                foreach (var m in entry.Kitbash.Members)
                    affected.Add(AccessoryAdapter.DescribeSlot(chaCtrl, m.Slot, AccessoryAdapter.GetPart(chaCtrl, m.Slot)));
                MiniJson.Add(payload, "affected", affected);
            }
            else if (kind == "clothes") MiniJson.Add(payload, "clothes_parts", ClothesAdapter.Describe(chaCtrl));
            else if (kind == "face_detail") MiniJson.Add(payload, "face_details", FaceDetailAdapter.Describe(chaCtrl));
            else if (entry.HeadChange != null) HeadAdapter.Describe(chaCtrl, payload);
            else MiniJson.Add(payload, "hair_parts", HairAdapter.Describe(chaCtrl));
            return BuildOkResponse(requestId, payload);
        }

        private List<KeyValuePair<string, object>> HandleShapeSet(string requestId, Dictionary<string, object> req)
        {
            if (_needsResync)
            {
                return BuildErrorResponse(requestId, "needs_resync", "Bridge state is locked (needs_resync). Call character_state to resync.");
            }

            ChaControl chaCtrl;
            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }

            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (string.IsNullOrEmpty(requestedHandle))
            {
                return BuildErrorResponse(requestId, "invalid_request", "shape_set requires character_handle.");
            }
            if (!string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(
                    requestId,
                    "stale_handle",
                    "Character handle is no longer valid (reason: " + _lastHandleReason + ").");
            }

            string requestedRev = MiniJson.GetString(req, "revision", null);
            if (string.IsNullOrEmpty(requestedRev))
            {
                return BuildErrorResponse(requestId, "invalid_request", "shape_set requires latest revision.");
            }
            if (!string.Equals(requestedRev, _revision, StringComparison.Ordinal))
            {
                return BuildErrorResponse(
                    requestId,
                    "stale_revision",
                    "Revision is stale. Read character_state again before editing.");
            }

            object rawEditsObj;
            List<object> rawEdits = req.TryGetValue("edits", out rawEditsObj) ? rawEditsObj as List<object> : null;
            if (rawEdits == null || rawEdits.Count == 0)
            {
                return BuildErrorResponse(requestId, "invalid_request", "shape_set requires a non-empty edits array.");
            }

            string oldRevision = _revision;
            bool uiSynced = false;
            bool resync = false;
            List<ShapeEditor.ShapeEdit> snapshots = null;
            List<object> applied;
            try
            {
                object opt;
                bool extended = req.TryGetValue("extended", out opt) && opt is bool && (bool)opt;
                applied = ShapeEditor.ApplyBatch(chaCtrl, MakerAPI.GetMakerBase(), rawEdits, extended, out uiSynced, out resync, out snapshots);
            }
            catch (ArgumentException argEx)
            {
                return BuildErrorResponse(requestId, "invalid_request", argEx.Message);
            }
            catch (Exception ex)
            {
                if (resync) _needsResync = true;
                SyncMakerState();
                return BuildErrorResponse(requestId, _needsResync ? "needs_resync" : "edit_failed", ex.Message);
            }

            if (resync) _needsResync = true;

            string editId = RegisterJournalEntry(new EditJournalEntry
            {
                Kind = "shape",
                ShapeSnapshots = snapshots
            });

            // Refresh state fingerprint & mint new revision immediately from live ChaControl values.
            SyncMakerState();

            var payload = MiniJson.NewObject();
            MiniJson.Add(payload, "edit_id", editId);
            MiniJson.Add(payload, "character_handle", _activeHandle);
            MiniJson.Add(payload, "old_revision", oldRevision);
            MiniJson.Add(payload, "revision", _revision);
            MiniJson.Add(payload, "ui_synced", uiSynced);
            MiniJson.Add(payload, "needs_resync", _needsResync);
            MiniJson.Add(payload, "applied", applied);
            return BuildOkResponse(requestId, payload);
        }

        private List<KeyValuePair<string, object>> HandleBoneList(string requestId, Dictionary<string, object> req)
        {
            ChaControl chaCtrl;
            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }

            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (!string.IsNullOrEmpty(requestedHandle) &&
                !string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(
                    requestId,
                    "stale_handle",
                    "Character handle is no longer valid (reason: " + _lastHandleReason + ").");
            }

            string filter = MiniJson.GetString(req, "filter", string.Empty);
            string scope = MiniJson.GetString(req, "scope", "face").ToLowerInvariant();
            if (scope != "face" && scope != "head" && scope != "all")
            {
                return BuildErrorResponse(requestId, "invalid_request", "scope must be 'face', 'head', or 'all'.");
            }

            bool modifiedOnly = false;
            object modObj;
            if (req.TryGetValue("modified_only", out modObj) && modObj is bool)
            {
                modifiedOnly = (bool)modObj;
            }

            int offset = 0;
            if (req.ContainsKey("offset") && req["offset"] != null)
            {
                if (!MiniJson.TryGetInt(req, "offset", out offset) || offset < 0)
                {
                    return BuildErrorResponse(requestId, "invalid_request", "offset must be a non-negative integer.");
                }
            }

            int limit = 40;
            if (req.ContainsKey("limit") && req["limit"] != null)
            {
                if (!MiniJson.TryGetInt(req, "limit", out limit) || limit < 1 || limit > 128)
                {
                    return BuildErrorResponse(requestId, "invalid_request", "limit must be an integer in [1, 128].");
                }
            }

            try
            {
                List<KeyValuePair<string, object>> data = AbmxAdapter.ListBones(chaCtrl, filter, scope, modifiedOnly, offset, limit);
                MiniJson.Add(data, "character_handle", _activeHandle);
                MiniJson.Add(data, "revision", _revision);
                return BuildOkResponse(requestId, data);
            }
            catch (InvalidOperationException ex)
            {
                return BuildErrorResponse(requestId, "plugin_unavailable", ex.Message);
            }
        }

        private List<KeyValuePair<string, object>> TryStartBoneEdit(
            string requestId,
            Dictionary<string, object> req,
            out ChaControl chaCtrl,
            out List<AbmxAdapter.ModifierSnapshot> snapshots,
            out string editId)
        {
            chaCtrl = null;
            snapshots = null;
            editId = null;

            if (_needsResync)
            {
                return BuildErrorResponse(requestId, "needs_resync", "Bridge state is locked (needs_resync). Call character_state to resync.");
            }

            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }

            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (string.IsNullOrEmpty(requestedHandle))
            {
                return BuildErrorResponse(requestId, "invalid_request", "bone_edit requires character_handle.");
            }
            if (!string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_handle", "Character handle is no longer valid (reason: " + _lastHandleReason + ").");
            }

            string requestedRev = MiniJson.GetString(req, "revision", null);
            if (string.IsNullOrEmpty(requestedRev))
            {
                return BuildErrorResponse(requestId, "invalid_request", "bone_edit requires latest revision.");
            }
            if (!string.Equals(requestedRev, _revision, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_revision", "Revision is stale. Read character_state again before editing.");
            }

            object rawEditsObj;
            List<object> rawEdits = req.TryGetValue("edits", out rawEditsObj) ? rawEditsObj as List<object> : null;

            bool resync = false;
            try
            {
                List<AbmxAdapter.BoneEditSpec> specs = AbmxAdapter.ParseAndValidateEdits(rawEdits);
                snapshots = AbmxAdapter.ApplyEdits(chaCtrl, specs, out resync);
            }
            catch (ArgumentException argEx)
            {
                return BuildErrorResponse(requestId, "invalid_request", argEx.Message);
            }
            catch (InvalidOperationException opEx)
            {
                if (resync) _needsResync = true;
                return BuildErrorResponse(requestId, _needsResync ? "needs_resync" : "plugin_unavailable", opEx.Message);
            }
            catch (Exception ex)
            {
                if (resync) _needsResync = true;
                return BuildErrorResponse(requestId, _needsResync ? "needs_resync" : "edit_failed", ex.Message);
            }

            if (resync) _needsResync = true;
            editId = RegisterJournalEntry(new EditJournalEntry
            {
                Kind = "bone",
                BoneSnapshots = snapshots
            });
            return null;
        }

        private List<KeyValuePair<string, object>> FinishBoneEdit(
            string requestId,
            ChaControl chaCtrl,
            string oldRevision,
            string editId,
            List<AbmxAdapter.ModifierSnapshot> snapshots)
        {
            SyncMakerState();
            List<object> applied = AbmxAdapter.ReadPostApplySummary(chaCtrl, snapshots);
            var payload = MiniJson.NewObject();
            MiniJson.Add(payload, "edit_id", editId);
            MiniJson.Add(payload, "character_handle", _activeHandle);
            MiniJson.Add(payload, "old_revision", oldRevision);
            MiniJson.Add(payload, "revision", _revision);
            MiniJson.Add(payload, "needs_resync", _needsResync);
            MiniJson.Add(payload, "applied", applied);
            return BuildOkResponse(requestId, payload);
        }

        private List<KeyValuePair<string, object>> HandleOverlaySet(string requestId, Dictionary<string, object> req)
        {
            if (_needsResync)
            {
                return BuildErrorResponse(requestId, "needs_resync", "Bridge state is locked (needs_resync). Call character_state to resync.");
            }

            ChaControl chaCtrl;
            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }

            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (string.IsNullOrEmpty(requestedHandle))
            {
                return BuildErrorResponse(requestId, "invalid_request", "overlay_set requires character_handle.");
            }
            if (!string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_handle", "Character handle is no longer valid (reason: " + _lastHandleReason + ").");
            }

            string requestedRev = MiniJson.GetString(req, "revision", null);
            if (string.IsNullOrEmpty(requestedRev))
            {
                return BuildErrorResponse(requestId, "invalid_request", "overlay_set requires latest revision.");
            }
            if (!string.Equals(requestedRev, _revision, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_revision", "Revision is stale. Read character_state again before editing.");
            }

            string texType = MiniJson.GetString(req, "tex_type", null);
            string inputId = MiniJson.GetString(req, "input_id", null);

            string oldRevision = _revision;
            bool resync = false;
            List<KeyValuePair<string, object>> payload = null;
            List<SkinOverlayAdapter.OverlaySlotSnapshot> snapshots;
            try
            {
                snapshots = SkinOverlayAdapter.SetOverlayFromSessionInput(
                    chaCtrl, _inputsDir, texType, inputId, out payload, out resync);
            }
            catch (ArgumentException argEx)
            {
                return BuildErrorResponse(requestId, "invalid_request", argEx.Message);
            }
            catch (InvalidOperationException opEx)
            {
                if (resync) _needsResync = true;
                return BuildErrorResponse(requestId, _needsResync ? "needs_resync" : "plugin_unavailable", opEx.Message);
            }
            catch (Exception ex)
            {
                if (resync) _needsResync = true;
                return BuildErrorResponse(requestId, _needsResync ? "needs_resync" : "edit_failed", ex.Message);
            }

            if (resync) _needsResync = true;
            string editId = RegisterJournalEntry(new EditJournalEntry
            {
                Kind = "overlay",
                OverlaySnapshots = snapshots
            });

            SyncMakerState();
            MiniJson.Add(payload, "edit_id", editId);
            MiniJson.Add(payload, "character_handle", _activeHandle);
            MiniJson.Add(payload, "old_revision", oldRevision);
            MiniJson.Add(payload, "revision", _revision);
            MiniJson.Add(payload, "needs_resync", _needsResync);
            return BuildOkResponse(requestId, payload);
        }

        private List<KeyValuePair<string, object>> TryStartRevertEdit(
            string requestId,
            Dictionary<string, object> req,
            out ChaControl chaCtrl,
            out EditJournalEntry entry)
        {
            chaCtrl = null;
            entry = null;

            if (_needsResync)
            {
                return BuildErrorResponse(requestId, "needs_resync", "Bridge state is locked (needs_resync). Call character_state to resync.");
            }

            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }

            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (string.IsNullOrEmpty(requestedHandle) || !string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_handle", "Character handle is no longer valid (reason: " + _lastHandleReason + ").");
            }

            string requestedRev = MiniJson.GetString(req, "revision", null);
            if (string.IsNullOrEmpty(requestedRev) || !string.Equals(requestedRev, _revision, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_revision", "Revision is stale. Read character_state again before reverting.");
            }

            string editId = MiniJson.GetString(req, "edit_id", string.Empty).Trim();
            if (string.IsNullOrEmpty(editId) || !_editJournal.TryGetValue(editId, out entry))
            {
                return BuildErrorResponse(requestId, "unknown_edit_id", "No revertible edit found for edit_id '" + editId + "' on the current character.");
            }

            foreach (var other in _editJournal.Values)
            {
                if ((entry.ShaderEdit != null || other.ShaderEdit != null) && other.Sequence > entry.Sequence)
                    return BuildErrorResponse(requestId, "edit_conflict", "Undo later edits first when a shader swap is active.");
            }
            try
            {
                if (entry.Kitbash != null)
                {
                    if (!KitbashAdapter.Matches(chaCtrl, entry.Kitbash))
                        return BuildErrorResponse(requestId, "edit_conflict", "Accessory group, outfit or hair flags changed.");
                    KitbashAdapter.Restore(chaCtrl, entry.Kitbash);
                }
                else if (entry.Kind == "clothes")
                {
                    if (!ClothesAdapter.Matches(chaCtrl, entry.ClothesChanges))
                        return BuildErrorResponse(requestId, "edit_conflict", "Switch back to the original outfit and undo newer changes first.");
                    ClothesAdapter.Restore(chaCtrl, entry.ClothesChanges);
                }
                else if (entry.Kind == "face_detail")
                {
                    if (!FaceDetailAdapter.Matches(chaCtrl, entry.FaceChanges))
                        return BuildErrorResponse(requestId, "edit_conflict", "Face details changed. Undo newer changes first.");
                    FaceDetailAdapter.Restore(chaCtrl, entry.FaceChanges);
                }
                else if (entry.HeadChange != null)
                {
                    if (chaCtrl.fileFace.headId != entry.HeadChange.After)
                        return BuildErrorResponse(requestId, "edit_conflict", "Head changed. Undo newer changes first.");
                    HeadAdapter.Write(chaCtrl, entry.HeadChange.Before);
                }
                else if (entry.Kind == "hair")
                {
                    if (!HairAdapter.Matches(chaCtrl, entry.HairChanges))
                        return BuildErrorResponse(requestId, "edit_conflict", "Hair has changed since this edit. Undo newer changes first.");
                    HairAdapter.Restore(chaCtrl, entry.HairChanges);
                }
                else if (entry.Kind == "shape")
                {
                    bool uiSynced;
                    bool ok = ShapeEditor.RestoreSnapshots(chaCtrl, MakerAPI.GetMakerBase(), entry.ShapeSnapshots, out uiSynced);
                    if (!ok) _needsResync = true;
                }
                else if (entry.Kind == "bone")
                {
                    AbmxAdapter.RestoreSnapshots(chaCtrl, entry.BoneSnapshots);
                }
                else if (entry.Kind == "overlay")
                {
                    SkinOverlayAdapter.RestoreSnapshots(chaCtrl, entry.OverlaySnapshots);
                }
                else if (entry.Kind == "accessory")
                {
                    AccessoryAdapter.RestoreSnapshots(chaCtrl, MakerAPI.GetMakerBase(), entry.AccessorySnapshots);
                }
                else if (entry.Kind == "clothes_overlay")
                {
                    ClothesOverlayAdapter.RestoreSnapshot(chaCtrl, entry.ClothesOverlaySnapshot);
                }
                else if (entry.Kind == "shader")
                {
                    if (!MaterialEditorAdapter.ShaderMatches(chaCtrl, entry.ShaderEdit))
                        return BuildErrorResponse(requestId, "edit_conflict", "Shader, accessory or coordinate changed.");
                    MaterialEditorAdapter.RestoreShader(chaCtrl, entry.ShaderEdit);
                    entry.ShaderEdit.Release();
                    _lastFingerprint = null;
                }
                else if (entry.Kind == "material")
                {
                    MaterialEditorAdapter.RestoreSnapshots(chaCtrl, entry.MaterialSnapshots);
                    _lastFingerprint = null;
                }
                else
                {
                    return BuildErrorResponse(requestId, "internal_error", "Unknown journal kind: " + entry.Kind);
                }
            }
            catch (Exception ex)
            {
                _needsResync = true;
                return BuildErrorResponse(requestId, "needs_resync", "Revert failed: " + ex.Message);
            }

            _editJournal.Remove(editId);
            return null;
        }

        private List<KeyValuePair<string, object>> FinishRevertEdit(
            string requestId,
            ChaControl chaCtrl,
            string oldRevision,
            EditJournalEntry entry)
        {
            SyncMakerState();
            var payload = MiniJson.NewObject();
            MiniJson.Add(payload, "reverted_edit_id", entry.EditId);
            MiniJson.Add(payload, "kind", entry.Kind);
            MiniJson.Add(payload, "character_handle", _activeHandle);
            MiniJson.Add(payload, "old_revision", oldRevision);
            MiniJson.Add(payload, "revision", _revision);
            MiniJson.Add(payload, "needs_resync", _needsResync);
            if (entry.Kind == "bone")
            {
                MiniJson.Add(payload, "bones_after", AbmxAdapter.ReadPostApplySummary(chaCtrl, entry.BoneSnapshots));
            }
            else if (entry.Kind == "overlay")
            {
                MiniJson.Add(payload, "skin_overlays", SkinOverlayAdapter.ReadOverlaySummary(chaCtrl));
            }
            else if (entry.Kind == "accessory")
            {
                MiniJson.Add(payload, "accessories_after", AccessoryAdapter.DescribeAllEquipped(chaCtrl));
            }
            else if (entry.Kind == "clothes_overlay")
            {
                MiniJson.Add(payload, "clothes_overlays", ClothesOverlayAdapter.ReadClothesOverlaySummary(chaCtrl));
            }
            return BuildOkResponse(requestId, payload);
        }

        private List<KeyValuePair<string, object>> HandleClothesUvExport(string requestId, Dictionary<string, object> req)
        {
            ChaControl chaCtrl;
            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }
            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (!string.IsNullOrEmpty(requestedHandle) && !string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_handle", "Character handle is no longer valid (reason: " + _lastHandleReason + ").");
            }

            string clothesId = MiniJson.GetString(req, "clothes_id", null);
            string mode = MiniJson.GetString(req, "mode", "both").ToLowerInvariant();
            if (mode != "base" && mode != "uv_guide" && mode != "both")
            {
                return BuildErrorResponse(requestId, "invalid_request", "mode must be 'base', 'uv_guide', or 'both'.");
            }
            int uvSize = 512;
            if (req.ContainsKey("uv_size") && req["uv_size"] != null)
            {
                if (!MiniJson.TryGetInt(req, "uv_size", out uvSize) || uvSize < 256 || uvSize > 1024)
                {
                    return BuildErrorResponse(requestId, "invalid_request", "uv_size must be an integer in [256, 1024].");
                }
            }

            try
            {
                var data = ClothesOverlayAdapter.ExportBaseAndUvGuide(chaCtrl, _capturesDir, clothesId, mode, uvSize);
                MiniJson.Add(data, "character_handle", _activeHandle);
                MiniJson.Add(data, "revision", _revision);
                return BuildOkResponse(requestId, data);
            }
            catch (ArgumentException argEx)
            {
                return BuildErrorResponse(requestId, "invalid_request", argEx.Message);
            }
            catch (InvalidOperationException opEx)
            {
                return BuildErrorResponse(requestId, "plugin_unavailable", opEx.Message);
            }
        }

        private List<KeyValuePair<string, object>> HandleClothesOverlaySet(string requestId, Dictionary<string, object> req)
        {
            if (_needsResync) return BuildErrorResponse(requestId, "needs_resync", "Bridge state is locked (needs_resync).");
            ChaControl chaCtrl;
            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }
            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (string.IsNullOrEmpty(requestedHandle) || !string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_handle", "Character handle is no longer valid.");
            }
            string requestedRev = MiniJson.GetString(req, "revision", null);
            if (string.IsNullOrEmpty(requestedRev) || !string.Equals(requestedRev, _revision, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_revision", "Revision is stale. Read character_state again.");
            }

            string clothesId = MiniJson.GetString(req, "clothes_id", null);
            string inputId = MiniJson.GetString(req, "input_id", null);
            bool overrideBase = false;
            object ovObj;
            if (req.TryGetValue("override_base", out ovObj) && ovObj is bool) overrideBase = (bool)ovObj;

            string oldRev = _revision;
            bool resync = false;
            List<KeyValuePair<string, object>> payload = null;
            ClothesOverlayAdapter.ClothesOverlaySnapshot snap;
            try
            {
                snap = ClothesOverlayAdapter.SetClothesOverlay(chaCtrl, _inputsDir, clothesId, inputId, overrideBase, out payload, out resync);
            }
            catch (ArgumentException argEx)
            {
                return BuildErrorResponse(requestId, "invalid_request", argEx.Message);
            }
            catch (InvalidOperationException opEx)
            {
                if (resync) _needsResync = true;
                return BuildErrorResponse(requestId, _needsResync ? "needs_resync" : "plugin_unavailable", opEx.Message);
            }
            catch (Exception ex)
            {
                if (resync) _needsResync = true;
                return BuildErrorResponse(requestId, _needsResync ? "needs_resync" : "edit_failed", ex.Message);
            }

            if (resync) _needsResync = true;
            string editId = RegisterJournalEntry(new EditJournalEntry
            {
                Kind = "clothes_overlay",
                ClothesOverlaySnapshot = snap
            });

            SyncMakerState();
            MiniJson.Add(payload, "edit_id", editId);
            MiniJson.Add(payload, "character_handle", _activeHandle);
            MiniJson.Add(payload, "old_revision", oldRev);
            MiniJson.Add(payload, "revision", _revision);
            MiniJson.Add(payload, "needs_resync", _needsResync);
            return BuildOkResponse(requestId, payload);
        }

        private List<KeyValuePair<string, object>> HandleMaterialList(string requestId, Dictionary<string, object> req)
        {
            ChaControl chaCtrl;
            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }
            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (!string.IsNullOrEmpty(requestedHandle) && !string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_handle", "Character handle is no longer valid.");
            }

            string objectType = MiniJson.GetString(req, "object_type", "clothing");
            string filter = MiniJson.GetString(req, "filter", string.Empty);
            int? slotFilter = null;
            if (req.ContainsKey("slot") && req["slot"] != null)
            {
                int s;
                if (!MiniJson.TryGetInt(req, "slot", out s) || s < 0)
                {
                    return BuildErrorResponse(requestId, "invalid_request", "slot must be a non-negative integer.");
                }
                slotFilter = s;
            }

            try
            {
                var data = MaterialEditorAdapter.ListMaterials(chaCtrl, objectType, slotFilter, filter);
                MiniJson.Add(data, "character_handle", _activeHandle);
                MiniJson.Add(data, "revision", _revision);
                return BuildOkResponse(requestId, data);
            }
            catch (InvalidOperationException opEx)
            {
                return BuildErrorResponse(requestId, "plugin_unavailable", opEx.Message);
            }
        }

        private List<KeyValuePair<string, object>> HandleMaterialSet(string requestId, Dictionary<string, object> req, bool shader = false)
        {
            if (_needsResync) return BuildErrorResponse(requestId, "needs_resync", "Bridge state is locked (needs_resync).");
            ChaControl chaCtrl;
            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }
            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (string.IsNullOrEmpty(requestedHandle) || !string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_handle", "Character handle is no longer valid.");
            }
            string requestedRev = MiniJson.GetString(req, "revision", null);
            if (string.IsNullOrEmpty(requestedRev) || !string.Equals(requestedRev, _revision, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_revision", "Revision is stale. Read character_state again.");
            }

            object editsObj;
            var rawEdits = req.TryGetValue("edits", out editsObj) ? editsObj as List<object> : null;
            string oldRev = _revision;
            bool resync = false;
            List<object> applied;
            List<MaterialEditorAdapter.MaterialEditSnapshot> snaps;
            try
            {
                if (shader)
                {
                    int count = 0;
                    foreach (var previous in _editJournal.Values) if (previous.ShaderEdit != null) count++;
                    if (count >= 8) throw new ArgumentException("Revert an accessory shader before adding another (limit 8).");
                    var swap = MaterialEditorAdapter.SwapShader(chaCtrl, req, ref resync);
                    string id = RegisterJournalEntry(new EditJournalEntry { Kind = "shader", ShaderEdit = swap });
                    _lastFingerprint = null;
                    SyncMakerState();
                    var result = MiniJson.NewObject();
                    MiniJson.Add(result, "edit_id", id);
                    MiniJson.Add(result, "character_handle", _activeHandle);
                    MiniJson.Add(result, "revision", _revision);
                    MiniJson.Add(result, "before", swap.Before);
                    MiniJson.Add(result, "after", swap.After);
                    MiniJson.Add(result, "supports_main_tex", swap.Target.HasProperty("_MainTex"));
                    return BuildOkResponse(requestId, result);
                }
                snaps = MaterialEditorAdapter.ApplyBatch(chaCtrl, _inputsDir, rawEdits, out applied, out resync);
            }
            catch (ArgumentException argEx)
            {
                return BuildErrorResponse(requestId, "invalid_request", argEx.Message);
            }
            catch (InvalidOperationException opEx)
            {
                if (resync) _needsResync = true;
                return BuildErrorResponse(requestId, _needsResync ? "needs_resync" : "plugin_unavailable", opEx.Message);
            }
            catch (Exception ex)
            {
                if (resync) _needsResync = true;
                return BuildErrorResponse(requestId, _needsResync ? "needs_resync" : "edit_failed", ex.Message);
            }

            if (resync) _needsResync = true;
            string editId = RegisterJournalEntry(new EditJournalEntry
            {
                Kind = "material",
                MaterialSnapshots = snaps
            });

            // Force revision refresh even if material color isn't in core shape fingerprint
            _lastFingerprint = null;
            SyncMakerState();

            var payload = MiniJson.NewObject();
            MiniJson.Add(payload, "edit_id", editId);
            MiniJson.Add(payload, "character_handle", _activeHandle);
            MiniJson.Add(payload, "old_revision", oldRev);
            MiniJson.Add(payload, "revision", _revision);
            MiniJson.Add(payload, "needs_resync", _needsResync);
            MiniJson.Add(payload, "applied", applied);
            return BuildOkResponse(requestId, payload);
        }

        private List<KeyValuePair<string, object>> TryStartCoordinateSet(
            string requestId,
            Dictionary<string, object> req,
            out ChaControl chaCtrl,
            out int prevCoord,
            out int newCoord)
        {
            chaCtrl = null;
            prevCoord = 0;
            newCoord = 0;
            if (_needsResync) return BuildErrorResponse(requestId, "needs_resync", "Bridge state is locked (needs_resync).");

            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }
            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (string.IsNullOrEmpty(requestedHandle) || !string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_handle", "Character handle is no longer valid.");
            }
            string requestedRev = MiniJson.GetString(req, "revision", null);
            if (string.IsNullOrEmpty(requestedRev) || !string.Equals(requestedRev, _revision, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_revision", "Revision is stale. Read character_state again.");
            }

            if (!MiniJson.TryGetInt(req, "coordinate_type", out newCoord) || newCoord < 0 ||
                chaCtrl.chaFile.coordinate == null || newCoord >= chaCtrl.chaFile.coordinate.Length)
            {
                return BuildErrorResponse(requestId, "invalid_request", "coordinate_type is out of range.");
            }

            prevCoord = chaCtrl.fileStatus != null ? chaCtrl.fileStatus.coordinateType : 0;
            if (prevCoord != newCoord)
            {
                // Persist current coordinate into chaFile before switching so no unsaved outfit edits are lost.
                chaCtrl.AssignCoordinate((ChaFileDefine.CoordinateType)prevCoord);
                chaCtrl.ChangeCoordinateTypeAndReload((ChaFileDefine.CoordinateType)newCoord, true);
                CustomBase cb = MakerAPI.GetMakerBase();
                if (cb != null) cb.updateCustomUI = true;
            }
            return null;
        }

        private List<KeyValuePair<string, object>> FinishCoordinateSet(
            string requestId,
            ChaControl chaCtrl,
            string oldRevision,
            int prevCoord,
            int newCoord)
        {
            SyncMakerState();
            int actual = chaCtrl.fileStatus != null ? chaCtrl.fileStatus.coordinateType : 0;
            var payload = MiniJson.NewObject();
            MiniJson.Add(payload, "character_handle", _activeHandle);
            MiniJson.Add(payload, "old_revision", oldRevision);
            MiniJson.Add(payload, "revision", _revision);
            MiniJson.Add(payload, "previous_coordinate_type", prevCoord);
            MiniJson.Add(payload, "coordinate_type", actual);
            MiniJson.Add(payload, "coordinate_type_name", GetCoordinateTypeName(actual));
            MiniJson.Add(payload, "clothes_overlays", ClothesOverlayAdapter.ReadClothesOverlaySummary(chaCtrl));
            return BuildOkResponse(requestId, payload);
        }

        private List<KeyValuePair<string, object>> HandleAssetSearch(string requestId, Dictionary<string, object> req)
        {
            ChaControl chaCtrl;
            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }

            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (!string.IsNullOrEmpty(requestedHandle) && !string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_handle", "Character handle is no longer valid (reason: " + _lastHandleReason + ").");
            }

            string category = MiniJson.GetString(req, "category", "all");
            string query = MiniJson.GetString(req, "query", string.Empty);
            string source = MiniJson.GetString(req, "source", "all");
            int offset = 0;
            if (req.ContainsKey("offset") && req["offset"] != null)
            {
                if (!MiniJson.TryGetInt(req, "offset", out offset) || offset < 0)
                {
                    return BuildErrorResponse(requestId, "invalid_request", "offset must be a non-negative integer.");
                }
            }
            int limit = 16;
            if (req.ContainsKey("limit") && req["limit"] != null)
            {
                if (!MiniJson.TryGetInt(req, "limit", out limit) || limit < 1 || limit > AssetCatalogAdapter.MaxSearchLimit)
                {
                    return BuildErrorResponse(requestId, "invalid_request", "limit must be in [1, " + AssetCatalogAdapter.MaxSearchLimit + "].");
                }
            }

            try
            {
                var data = AssetCatalogAdapter.SearchAssets(chaCtrl, category, query, source, offset, limit);
                MiniJson.Add(data, "character_handle", _activeHandle);
                MiniJson.Add(data, "revision", _revision);
                return BuildOkResponse(requestId, data);
            }
            catch (ArgumentException argEx)
            {
                return BuildErrorResponse(requestId, "invalid_request", argEx.Message);
            }
        }

        private List<KeyValuePair<string, object>> HandleAssetPreview(string requestId, Dictionary<string, object> req)
        {
            ChaControl chaCtrl;
            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }

            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (!string.IsNullOrEmpty(requestedHandle) && !string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_handle", "Character handle is no longer valid (reason: " + _lastHandleReason + ").");
            }

            object rawIdsObj;
            var rawIds = req.TryGetValue("asset_ids", out rawIdsObj) ? rawIdsObj as List<object> : null;
            if (rawIds == null || rawIds.Count == 0 || rawIds.Count > AssetCatalogAdapter.MaxPreviewCount)
            {
                return BuildErrorResponse(requestId, "invalid_request", "asset_ids must contain 1.." + AssetCatalogAdapter.MaxPreviewCount + " strings.");
            }
            var ids = new List<string>(rawIds.Count);
            for (int i = 0; i < rawIds.Count; i++)
            {
                string s = rawIds[i] as string;
                if (string.IsNullOrEmpty(s))
                {
                    return BuildErrorResponse(requestId, "invalid_request", "asset_ids[" + i + "] must be a non-empty string.");
                }
                ids.Add(s);
            }

            try
            {
                var data = AssetCatalogAdapter.ExportAssetThumbnails(chaCtrl, _capturesDir, ids);
                MiniJson.Add(data, "character_handle", _activeHandle);
                MiniJson.Add(data, "revision", _revision);
                return BuildOkResponse(requestId, data);
            }
            catch (ArgumentException argEx)
            {
                return BuildErrorResponse(requestId, "invalid_request", argEx.Message);
            }
        }

        private List<KeyValuePair<string, object>> TryStartAccessoryOp(
            string requestId,
            string op,
            Dictionary<string, object> req,
            out ChaControl chaCtrl,
            out List<int> affectedSlots,
            out int addedSlots,
            out string editId)
        {
            chaCtrl = null;
            affectedSlots = null;
            addedSlots = 0;
            editId = null;

            if (_needsResync)
            {
                return BuildErrorResponse(requestId, "needs_resync", "Bridge state is locked (needs_resync). Call character_state to resync.");
            }

            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }

            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (string.IsNullOrEmpty(requestedHandle) || !string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_handle", "Character handle is no longer valid (reason: " + _lastHandleReason + ").");
            }

            string requestedRev = MiniJson.GetString(req, "revision", null);
            if (string.IsNullOrEmpty(requestedRev) || !string.Equals(requestedRev, _revision, StringComparison.Ordinal))
            {
                return BuildErrorResponse(requestId, "stale_revision", "Revision is stale. Read character_state again before editing.");
            }

            bool allowAddSlot = false;
            object addObj;
            if (req.TryGetValue("allow_add_slot", out addObj) && addObj is bool) allowAddSlot = (bool)addObj;

            bool resync = false;
            List<AccessoryAdapter.SlotSnapshot> snapshots;
            try
            {
                CustomBase customBase = MakerAPI.GetMakerBase();
                if (op == "accessory_add")
                {
                    object itemsObj;
                    var rawItems = req.TryGetValue("items", out itemsObj) ? itemsObj as List<object> : null;
                    snapshots = AccessoryAdapter.ExecuteAddBatch(chaCtrl, customBase, rawItems, allowAddSlot, out affectedSlots, out addedSlots, out resync);
                }
                else if (op == "accessory_duplicate")
                {
                    object itemsObj;
                    var rawItems = req.TryGetValue("items", out itemsObj) ? itemsObj as List<object> : null;
                    snapshots = AccessoryAdapter.ExecuteDuplicateBatch(chaCtrl, customBase, rawItems, allowAddSlot, out affectedSlots, out addedSlots, out resync);
                }
                else if (op == "accessory_transform")
                {
                    object itemsObj;
                    var rawItems = req.TryGetValue("items", out itemsObj) ? itemsObj as List<object> : null;
                    snapshots = AccessoryAdapter.ExecuteTransformBatch(chaCtrl, customBase, rawItems, out affectedSlots, out resync);
                }
                else
                {
                    object slotsObj;
                    var rawSlots = req.TryGetValue("slots", out slotsObj) ? slotsObj as List<object> : null;
                    snapshots = AccessoryAdapter.ExecuteRemoveBatch(chaCtrl, customBase, rawSlots, out affectedSlots, out resync);
                }
            }
            catch (ArgumentException argEx)
            {
                return BuildErrorResponse(requestId, "invalid_request", argEx.Message);
            }
            catch (InvalidOperationException opEx)
            {
                if (resync) _needsResync = true;
                return BuildErrorResponse(requestId, _needsResync ? "needs_resync" : "edit_failed", opEx.Message);
            }
            catch (Exception ex)
            {
                if (resync) _needsResync = true;
                return BuildErrorResponse(requestId, _needsResync ? "needs_resync" : "edit_failed", ex.Message);
            }

            if (resync) _needsResync = true;
            editId = RegisterJournalEntry(new EditJournalEntry
            {
                Kind = "accessory",
                AccessorySnapshots = snapshots
            });
            return null;
        }

        private List<KeyValuePair<string, object>> FinishAccessoryOp(
            string requestId,
            string op,
            ChaControl chaCtrl,
            string oldRevision,
            string editId,
            List<int> affectedSlots,
            int addedSlots)
        {
            SyncMakerState();
            var slotSummaries = new List<object>();
            for (int i = 0; i < affectedSlots.Count; i++)
            {
                int slot = affectedSlots[i];
                slotSummaries.Add(AccessoryAdapter.DescribeSlot(chaCtrl, slot, AccessoryAdapter.GetPart(chaCtrl, slot)));
            }
            var payload = MiniJson.NewObject();
            MiniJson.Add(payload, "op", op);
            MiniJson.Add(payload, "edit_id", editId);
            MiniJson.Add(payload, "character_handle", _activeHandle);
            MiniJson.Add(payload, "old_revision", oldRevision);
            MiniJson.Add(payload, "revision", _revision);
            MiniJson.Add(payload, "needs_resync", _needsResync);
            MiniJson.Add(payload, "added_slots", addedSlots);
            MiniJson.Add(payload, "accessories_total_slots", AccessoryAdapter.GetSlotCount(chaCtrl));
            MiniJson.Add(payload, "affected", slotSummaries);
            return BuildOkResponse(requestId, payload);
        }

        private void ClearEditJournal()
        {
            foreach (var entry in _editJournal.Values)
                if (entry.ShaderEdit != null) entry.ShaderEdit.Release();
            _editJournal.Clear();
        }

        private string RegisterJournalEntry(EditJournalEntry entry)
        {
            _editSeq++;
            entry.Sequence = _editSeq;
            entry.EditId = entry.Kind + "_" + _editSeq.ToString(CultureInfo.InvariantCulture);
            _editJournal[entry.EditId] = entry;
            return entry.EditId;
        }

        private List<KeyValuePair<string, object>> HandleCardSaveNew(string requestId, Dictionary<string, object> req)
        {
            if (_needsResync)
            {
                return BuildErrorResponse(requestId, "needs_resync", "Bridge state is locked (needs_resync). Call character_state to resync.");
            }

            ChaControl chaCtrl;
            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }

            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (string.IsNullOrEmpty(requestedHandle))
            {
                return BuildErrorResponse(requestId, "invalid_request", "card_save_new requires character_handle.");
            }
            if (!string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(
                    requestId,
                    "stale_handle",
                    "Character handle is no longer valid (reason: " + _lastHandleReason + ").");
            }

            string requestedRev = MiniJson.GetString(req, "revision", null);
            if (string.IsNullOrEmpty(requestedRev))
            {
                return BuildErrorResponse(requestId, "invalid_request", "card_save_new requires latest revision.");
            }
            if (!string.Equals(requestedRev, _revision, StringComparison.Ordinal))
            {
                return BuildErrorResponse(
                    requestId,
                    "stale_revision",
                    "Revision is stale. Read character_state again before saving.");
            }

            object approvedObj;
            bool userApproved = req.TryGetValue("user_approved", out approvedObj) && approvedObj is bool && (bool)approvedObj;
            if (!userApproved)
            {
                return BuildErrorResponse(requestId, "approval_required", "card_save_new requires user_approved=true.");
            }

            string cardName = MiniJson.GetString(req, "card_name", null);
            bool refreshPhotos = true;
            object refreshObj;
            if (req.TryGetValue("refresh_photos", out refreshObj) && refreshObj is bool)
            {
                refreshPhotos = (bool)refreshObj;
            }

            bool resync = false;
            object reloadObj;
            if (req.TryGetValue("reload_saved", out reloadObj) && !(reloadObj is bool))
                return BuildErrorResponse(requestId, "invalid_request", "reload_saved must be boolean.");
            bool reload = reloadObj is bool && (bool)reloadObj;
            string savedPath;
            List<KeyValuePair<string, object>> saved;
            try
            {
                saved = CardSaver.SaveNewCard(chaCtrl, MakerAPI.GetMakerBase(), cardName, refreshPhotos, out resync, out savedPath);
            }
            catch (CardExistsException existsEx)
            {
                return BuildErrorResponse(requestId, "file_exists", existsEx.Message);
            }
            catch (ArgumentException argEx)
            {
                return BuildErrorResponse(requestId, "invalid_request", argEx.Message);
            }
            catch (Exception ex)
            {
                if (resync) _needsResync = true;
                return BuildErrorResponse(requestId, _needsResync ? "needs_resync" : "save_failed", ex.Message);
            }

            if (resync) _needsResync = true;

            // Never accept a caller-supplied path. A reload failure must not look like a failed save.
            if (reload && !_needsResync)
            {
                try
                {
                    var previousFace = chaCtrl.fileFace;
                    int head = previousFace.headId;
                    int oldHeadInstance = chaCtrl.objHead.GetInstanceID();
                    // Koikatsu LoadFileLimited returns false even on success (IL_00d9). Like the Maker,
                    // proceed only after a real load: the face block is deserialized into a new object.
                    chaCtrl.chaFile.LoadFileLimited(savedPath, chaCtrl.sex, true, true, true, true, true);
                    if (ReferenceEquals(previousFace, chaCtrl.fileFace))
                        throw new InvalidOperationException("LoadFileLimited did not replace the face block.");
                    chaCtrl.ChangeCoordinateType(true);
                    if (!chaCtrl.Reload(false, false, false, false))
                        throw new InvalidOperationException("Reload returned false.");
                    MakerAPI.GetMakerBase().updateCustomUI = true;
                    HeadAdapter.Verify(chaCtrl, head);
                    if (chaCtrl.objHead.GetInstanceID() == oldHeadInstance)
                        throw new InvalidOperationException("Reload did not rebuild the head.");
                    RotateHandleInternal(chaCtrl, "saved_card_reloaded");
                    HeadAdapter.Describe(chaCtrl, saved);
                    MiniJson.Add(saved, "reloaded", true);
                }
                catch (Exception ex)
                {
                    _needsResync = true;
                    ClearEditJournal();
                    MiniJson.Add(saved, "reloaded", false);
                    MiniJson.Add(saved, "reload_error", ex.Message);
                }
            }
            // Save updates chaFile.charaFileName; refresh fingerprint/revision so caller gets the latest revision.
            SyncMakerState();
            MiniJson.Add(saved, "character_handle", _activeHandle);
            MiniJson.Add(saved, "revision", _revision);
            MiniJson.Add(saved, "needs_resync", _needsResync);
            return BuildOkResponse(requestId, saved);
        }

        private List<KeyValuePair<string, object>> TryStartRenderPreview(
            string requestId,
            Dictionary<string, object> req,
            out ChaControl chaCtrl,
            out StudioOptions opts)
        {
            opts = null;
            string notReadyReason;
            if (!TryGetReadyCharacter(out chaCtrl, out notReadyReason))
            {
                return BuildErrorResponse(requestId, "not_ready", "Maker is not ready (" + notReadyReason + ").");
            }

            string requestedHandle = MiniJson.GetString(req, "character_handle", null);
            if (string.IsNullOrEmpty(requestedHandle))
            {
                return BuildErrorResponse(requestId, "invalid_request", "render_preview requires character_handle.");
            }
            if (!string.Equals(requestedHandle, _activeHandle, StringComparison.Ordinal))
            {
                return BuildErrorResponse(
                    requestId,
                    "stale_handle",
                    "Character handle is no longer valid (reason: " + _lastHandleReason + ").");
            }

            string requestedRev = MiniJson.GetString(req, "revision", null);
            if (!string.IsNullOrEmpty(requestedRev) &&
                !string.Equals(requestedRev, _revision, StringComparison.Ordinal))
            {
                return BuildErrorResponse(
                    requestId,
                    "stale_revision",
                    "Revision is stale. Read character_state again before rendering.");
            }

            try
            {
                opts = StudioOptions.Parse(req);
            }
            catch (ArgumentException argEx)
            {
                return BuildErrorResponse(requestId, "invalid_request", argEx.Message);
            }
            return null;
        }

        private List<KeyValuePair<string, object>> FinishRenderPreview(
            string requestId,
            ChaControl chaCtrl,
            StudioOptions opts,
            StudioCapture.StudioScope scope)
        {
            CustomBase customBase = MakerAPI.GetMakerBase();
            List<KeyValuePair<string, object>> capture = PreviewRenderer.RenderToSessionCapture(chaCtrl, customBase, _capturesDir, opts, scope);
            MiniJson.Add(capture, "character_handle", _activeHandle);
            MiniJson.Add(capture, "revision", _revision);
            return BuildOkResponse(requestId, capture);
        }

        private List<KeyValuePair<string, object>> HandleRenderPreview(string requestId, Dictionary<string, object> req)
        {
            ChaControl chaCtrl;
            StudioOptions opts;
            var err = TryStartRenderPreview(requestId, req, out chaCtrl, out opts);
            if (err != null) return err;
            try
            {
                return FinishRenderPreview(requestId, chaCtrl, opts, null);
            }
            catch (ArgumentException argEx)
            {
                return BuildErrorResponse(requestId, "invalid_request", argEx.Message);
            }
        }

        private void SyncMakerState()
        {
            ChaControl chaCtrl;
            string reason;
            if (!TryGetReadyCharacter(out chaCtrl, out reason))
            {
                if (_activeHandle != null)
                {
                    InvalidateHandle(reason);
                }
                return;
            }

            int instId = chaCtrl.GetInstanceID();
            ChaFileControl chaFile = chaCtrl.chaFile;
            if (_activeHandle == null ||
                instId != _trackedChaInstanceId ||
                !ReferenceEquals(chaFile, _trackedChaFile))
            {
                string rotateReason = _activeHandle == null ? "maker_ready" : "character_instance_changed";
                RotateHandleInternal(chaCtrl, rotateReason);
                return;
            }

            string fp = ComputeStateFingerprint(chaCtrl);
            if (!string.Equals(fp, _lastFingerprint, StringComparison.Ordinal))
            {
                _lastFingerprint = fp;
                _revisionSequence++;
                _revision = "rev_" + _revisionSequence.ToString(CultureInfo.InvariantCulture) + "_" + fp.Substring(0, 8);
            }
        }

        private void RotateHandle(string reason)
        {
            _lastHandleReason = reason;
            _activeHandle = null;
            _revision = null;
            _lastFingerprint = null;
            _trackedChaInstanceId = 0;
            _trackedChaFile = null;
            _needsResync = false;
            ClearEditJournal();

            ChaControl chaCtrl;
            string notReady;
            if (TryGetReadyCharacter(out chaCtrl, out notReady))
            {
                RotateHandleInternal(chaCtrl, reason);
            }
        }

        private void RotateHandleInternal(ChaControl chaCtrl, string reason)
        {
            ClearEditJournal();
            _makerGeneration++;
            _lastHandleReason = reason;
            _activeHandle = "ch_" + _makerGeneration.ToString(CultureInfo.InvariantCulture) + "_" +
                            Guid.NewGuid().ToString("N").Substring(0, 12);
            _trackedChaInstanceId = chaCtrl.GetInstanceID();
            _trackedChaFile = chaCtrl.chaFile;
            _lastFingerprint = ComputeStateFingerprint(chaCtrl);
            _revisionSequence++;
            _revision = "rev_" + _revisionSequence.ToString(CultureInfo.InvariantCulture) + "_" + _lastFingerprint.Substring(0, 8);
        }

        private void InvalidateHandle(string reason)
        {
            _lastHandleReason = reason;
            _activeHandle = null;
            _revision = null;
            _lastFingerprint = null;
            _trackedChaInstanceId = 0;
            _trackedChaFile = null;
            _needsResync = false;
            ClearEditJournal();
        }

        private static bool TryGetReadyCharacter(out ChaControl chaCtrl, out string notReadyReason)
        {
            chaCtrl = null;
            if (!MakerAPI.InsideMaker)
            {
                notReadyReason = "outside_maker";
                return false;
            }
            if (!MakerAPI.InsideAndLoaded)
            {
                notReadyReason = "maker_loading";
                return false;
            }
            chaCtrl = MakerAPI.GetCharacterControl();
            if (chaCtrl == null)
            {
                notReadyReason = "character_null";
                return false;
            }
            if (!chaCtrl.loadEnd)
            {
                chaCtrl = null;
                notReadyReason = "character_loading";
                return false;
            }
            if (chaCtrl.chaFile == null)
            {
                chaCtrl = null;
                notReadyReason = "chafile_null";
                return false;
            }
            notReadyReason = "ok";
            return true;
        }

        private List<KeyValuePair<string, object>> BuildMakerStatusPayload()
        {
            ChaControl chaCtrl;
            string reason;
            bool ready = TryGetReadyCharacter(out chaCtrl, out reason);

            var payload = MiniJson.NewObject();
            MiniJson.Add(payload, "status", ready ? "ready" : "not_ready");
            MiniJson.Add(payload, "reason", reason);
            MiniJson.Add(payload, "inside_maker", MakerAPI.InsideMaker);
            MiniJson.Add(payload, "inside_and_loaded", MakerAPI.InsideAndLoaded);
            MiniJson.Add(payload, "character_handle", ready ? _activeHandle : null);
            MiniJson.Add(payload, "revision", ready ? _revision : null);
            MiniJson.Add(payload, "needs_resync", _needsResync);
            MiniJson.Add(payload, "maker_generation", _makerGeneration);
            MiniJson.Add(payload, "last_handle_change_reason", _lastHandleReason);
            MiniJson.Add(payload, "capabilities", OptionalPluginProbe.BuildCapabilities(chaCtrl));

            var proc = MiniJson.NewObject();
            MiniJson.Add(proc, "pid", _pid);
            MiniJson.Add(proc, "process_name", "Koikatu");
            MiniJson.Add(proc, "unity_version", Application.unityVersion);
            MiniJson.Add(proc, "bridge_version", PluginVersion);
            MiniJson.Add(proc, "protocol_version", ProtocolVersion);
            MiniJson.Add(proc, "mode", BridgeMode);
            MiniJson.Add(payload, "process", proc);

            return payload;
        }

        private List<KeyValuePair<string, object>> BuildCharacterStatePayload(ChaControl chaCtrl)
        {
            var payload = MiniJson.NewObject();
            MiniJson.Add(payload, "character_handle", _activeHandle);
            MiniJson.Add(payload, "revision", _revision);
            MiniJson.Add(payload, "needs_resync", _needsResync);
            MiniJson.Add(payload, "maker_generation", _makerGeneration);

            // 1. Character & coordinate info
            ChaFileControl chaFile = chaCtrl.chaFile;
            ChaFileParameter param = chaCtrl.fileParam;
            ChaFileStatus status = chaCtrl.fileStatus;
            ChaFileCoordinate nowCoord = chaCtrl.nowCoordinate;

            var charaObj = MiniJson.NewObject();
            MiniJson.Add(charaObj, "sex", (int)chaCtrl.sex);
            MiniJson.Add(charaObj, "fullname", param != null ? (param.fullname ?? string.Empty) : string.Empty);
            MiniJson.Add(charaObj, "lastname", param != null ? (param.lastname ?? string.Empty) : string.Empty);
            MiniJson.Add(charaObj, "firstname", param != null ? (param.firstname ?? string.Empty) : string.Empty);
            MiniJson.Add(charaObj, "nickname", param != null ? (param.nickname ?? string.Empty) : string.Empty);
            MiniJson.Add(charaObj, "personality", param != null ? param.personality : 0);
            MiniJson.Add(charaObj, "chara_file_name", chaFile != null ? (chaFile.charaFileName ?? string.Empty) : string.Empty);
            HeadAdapter.Describe(chaCtrl, charaObj);
            MiniJson.Add(charaObj, "head_id", chaCtrl.fileFace != null ? chaCtrl.fileFace.headId : -1);
            MiniJson.Add(charaObj, "coordinate_type", status != null ? status.coordinateType : 0);
            MiniJson.Add(charaObj, "coordinate_type_name", GetCoordinateTypeName(status != null ? status.coordinateType : 0));
            MiniJson.Add(charaObj, "coordinate_name", nowCoord != null ? (nowCoord.coordinateName ?? string.Empty) : string.Empty);
            MiniJson.Add(charaObj, "coordinate_count", chaFile != null && chaFile.coordinate != null ? chaFile.coordinate.Length : 0);
            MiniJson.Add(payload, "character", charaObj);

            // 2. Face & body shape values (read live from ChaControl)
            var faceVals = ReadFaceShapes(chaCtrl);
            var bodyVals = ReadBodyShapes(chaCtrl);
            var faceNames = new List<object>();
            if (ChaFileDefine.cf_headshapename != null)
            {
                for (int i = 0; i < ChaFileDefine.cf_headshapename.Length; i++)
                {
                    faceNames.Add(ChaFileDefine.cf_headshapename[i]);
                }
            }
            var bodyNames = new List<object>();
            if (ChaFileDefine.cf_bodyshapename != null)
            {
                for (int i = 0; i < ChaFileDefine.cf_bodyshapename.Length; i++)
                {
                    bodyNames.Add(ChaFileDefine.cf_bodyshapename[i]);
                }
            }

            var shapesObj = MiniJson.NewObject();
            double min, max;
            MiniJson.Add(shapesObj, "slider_unlocker", ShapeEditor.GetLimits(out min, out max));
            MiniJson.Add(shapesObj, "extended_min", min);
            MiniJson.Add(shapesObj, "extended_max", max);
            MiniJson.Add(shapesObj, "face_count", faceVals.Count);
            MiniJson.Add(shapesObj, "body_count", bodyVals.Count);
            MiniJson.Add(shapesObj, "face", faceVals);
            MiniJson.Add(shapesObj, "body", bodyVals);
            MiniJson.Add(shapesObj, "face_names", faceNames);
            MiniJson.Add(shapesObj, "body_names", bodyNames);
            MiniJson.Add(payload, "shapes", shapesObj);

            // 3. Equipped counts & summary (clothes, hair, accessories including MoreAccessories via KKAPI)
            MiniJson.Add(payload, "equipped", BuildEquippedSummary(chaCtrl));
            MiniJson.Add(payload, "kitbash", KitbashAdapter.Describe(chaCtrl));
            MiniJson.Add(payload, "face_details", FaceDetailAdapter.Describe(chaCtrl));

            // 4. Camera & UI state
            MiniJson.Add(payload, "camera", PreviewRenderer.ReadCameraState(MakerAPI.GetMakerBase()));

            // 5. Skin / Iris & Clothes overlays summary (KSOX / KCOX)
            MiniJson.Add(payload, "skin_overlays", SkinOverlayAdapter.ReadOverlaySummary(chaCtrl));
            MiniJson.Add(payload, "clothes_overlays", ClothesOverlayAdapter.ReadClothesOverlaySummary(chaCtrl));

            // 6. Active plugins / capabilities
            MiniJson.Add(payload, "capabilities", OptionalPluginProbe.BuildCapabilities(chaCtrl));

            return payload;
        }

        private static List<object> ReadFaceShapes(ChaControl chaCtrl)
        {
            var result = new List<object>();
            float[] raw = chaCtrl.fileFace != null ? chaCtrl.fileFace.shapeValueFace : null;
            int count = raw != null ? raw.Length : (ChaFileDefine.cf_headshapename != null ? ChaFileDefine.cf_headshapename.Length : 0);
            for (int i = 0; i < count; i++)
            {
                float v = raw != null ? raw[i] : 0f;
                try { v = chaCtrl.GetShapeFaceValue(i); } catch { }
                result.Add(v);
            }
            return result;
        }

        private static List<object> ReadBodyShapes(ChaControl chaCtrl)
        {
            var result = new List<object>();
            float[] raw = chaCtrl.fileBody != null ? chaCtrl.fileBody.shapeValueBody : null;
            int count = raw != null ? raw.Length : (ChaFileDefine.cf_bodyshapename != null ? ChaFileDefine.cf_bodyshapename.Length : 0);
            for (int i = 0; i < count; i++)
            {
                float v = raw != null ? raw[i] : 0f;
                try { v = chaCtrl.GetShapeBodyValue(i); } catch { }
                result.Add(v);
            }
            return result;
        }

        private static List<KeyValuePair<string, object>> BuildEquippedSummary(ChaControl chaCtrl)
        {
            var obj = MiniJson.NewObject();

            // Clothes
            var clothesIds = new List<object>();
            int clothesEquipped = 0;
            int clothesTotal = 0;
            ChaFileClothes clothes = chaCtrl.nowCoordinate != null ? chaCtrl.nowCoordinate.clothes : null;
            if (clothes != null && clothes.parts != null)
            {
                clothesTotal = clothes.parts.Length;
                for (int i = 0; i < clothes.parts.Length; i++)
                {
                    int id = clothes.parts[i] != null ? clothes.parts[i].id : 0;
                    clothesIds.Add(id);
                    if (id > 0) clothesEquipped++;
                }
            }

            // Hair
            var hairIds = new List<object>();
            int hairEquipped = 0;
            int hairTotal = 0;
            ChaFileHair hair = chaCtrl.fileHair;
            if (hair != null && hair.parts != null)
            {
                hairTotal = hair.parts.Length;
                for (int i = 0; i < hair.parts.Length; i++)
                {
                    int id = hair.parts[i] != null ? hair.parts[i].id : 0;
                    hairIds.Add(id);
                    if (id > 0) hairEquipped++;
                }
            }

            // Accessories (detailed permanent IDs, parent bones, transforms, world positions)
            bool moreAccInstalled = false;
            try { moreAccInstalled = AccessoriesApi.MoreAccessoriesInstalled; } catch { }
            int accTotalSlots = AccessoryAdapter.GetSlotCount(chaCtrl);
            List<object> accSummary = AccessoryAdapter.DescribeAllEquipped(chaCtrl);
            int accEquipped = accSummary.Count;

            MiniJson.Add(obj, "clothes_slots_total", clothesTotal);
            MiniJson.Add(obj, "clothes_equipped", clothesEquipped);
            MiniJson.Add(obj, "clothes_ids", clothesIds);
            if (clothes != null && clothes.parts != null) MiniJson.Add(obj, "clothes_parts", ClothesAdapter.Describe(chaCtrl));
            MiniJson.Add(obj, "hair_slots_total", hairTotal);
            MiniJson.Add(obj, "hair_equipped", hairEquipped);
            MiniJson.Add(obj, "hair_ids", hairIds);
            if (hair != null && hair.parts != null) MiniJson.Add(obj, "hair_parts", HairAdapter.Describe(chaCtrl));
            MiniJson.Add(obj, "accessories_total_slots", accTotalSlots);
            MiniJson.Add(obj, "accessories_equipped", accEquipped);
            MiniJson.Add(obj, "more_accessories_installed", moreAccInstalled);
            MiniJson.Add(obj, "accessories", accSummary);
            return obj;
        }

        private static string ComputeStateFingerprint(ChaControl chaCtrl)
        {
            var sb = new StringBuilder(1024);
            sb.Append(chaCtrl.GetInstanceID()).Append('|');
            sb.Append(chaCtrl.sex).Append('|');
            if (chaCtrl.fileStatus != null) sb.Append(chaCtrl.fileStatus.coordinateType);
            sb.Append('|');
            if (chaCtrl.fileParam != null) sb.Append(chaCtrl.fileParam.fullname ?? string.Empty);
            sb.Append('|');
            if (chaCtrl.chaFile != null) sb.Append(chaCtrl.chaFile.charaFileName ?? string.Empty);
            sb.Append('|');
            if (chaCtrl.fileFace != null) sb.Append(chaCtrl.fileFace.headId);
            sb.Append("|F:");

            float[] faceRaw = chaCtrl.fileFace != null ? chaCtrl.fileFace.shapeValueFace : null;
            int fCount = faceRaw != null ? faceRaw.Length : (ChaFileDefine.cf_headshapename != null ? ChaFileDefine.cf_headshapename.Length : 0);
            for (int i = 0; i < fCount; i++)
            {
                float v = faceRaw != null ? faceRaw[i] : 0f;
                try { v = chaCtrl.GetShapeFaceValue(i); } catch { }
                sb.Append(v.ToString("R", CultureInfo.InvariantCulture)).Append(',');
            }

            sb.Append("|B:");
            float[] bodyRaw = chaCtrl.fileBody != null ? chaCtrl.fileBody.shapeValueBody : null;
            int bCount = bodyRaw != null ? bodyRaw.Length : (ChaFileDefine.cf_bodyshapename != null ? ChaFileDefine.cf_bodyshapename.Length : 0);
            for (int i = 0; i < bCount; i++)
            {
                float v = bodyRaw != null ? bodyRaw[i] : 0f;
                try { v = chaCtrl.GetShapeBodyValue(i); } catch { }
                sb.Append(v.ToString("R", CultureInfo.InvariantCulture)).Append(',');
            }

            FaceDetailAdapter.Fingerprint(chaCtrl, sb);
            sb.Append("|H:");
            if (chaCtrl.fileHair != null && chaCtrl.fileHair.parts != null)
            {
                for (int i = 0; i < chaCtrl.fileHair.parts.Length; i++)
                {
                    HairAdapter.AppendColors(sb, chaCtrl.fileHair.parts[i]);
                    sb.Append(chaCtrl.fileHair.parts[i] != null ? chaCtrl.fileHair.parts[i].id : -1).Append(',');
                }
            }

            sb.Append("|C:");
            if (chaCtrl.nowCoordinate != null && chaCtrl.nowCoordinate.clothes != null && chaCtrl.nowCoordinate.clothes.parts != null)
            {
                ClothesAdapter.Fingerprint(chaCtrl.nowCoordinate.clothes, sb);
                var cparts = chaCtrl.nowCoordinate.clothes.parts;
                for (int i = 0; i < cparts.Length; i++)
                {
                    sb.Append(cparts[i] != null ? cparts[i].id : -1).Append(',');
                }
            }

            sb.Append("|A:");
            try
            {
                int accCount = AccessoryAdapter.GetSlotCount(chaCtrl);
                sb.Append(accCount).Append(':');
                for (int i = 0; i < accCount; i++)
                {
                    ChaFileAccessory.PartsInfo p = AccessoryAdapter.GetPart(chaCtrl, i);
                    if (p != null && p.type != 120)
                    {
                        sb.Append(i).Append('=').Append(p.type).Append(':').Append(p.id).Append(':').Append(p.parentKey ?? string.Empty);
                        if (p.addMove != null && p.addMove.GetLength(0) >= 2 && p.addMove.GetLength(1) >= 3)
                        {
                            for (int c = 0; c < 2; c++)
                            {
                                for (int k = 0; k < 3; k++)
                                {
                                    Vector3 v = p.addMove[c, k];
                                    sb.Append(':').Append(v.x.ToString("R", CultureInfo.InvariantCulture))
                                      .Append(',').Append(v.y.ToString("R", CultureInfo.InvariantCulture))
                                      .Append(',').Append(v.z.ToString("R", CultureInfo.InvariantCulture));
                                }
                            }
                        }
                        if (p.color != null)
                        {
                            for (int ci = 0; ci < p.color.Length; ci++)
                            {
                                Color col = p.color[ci];
                                sb.Append(':').Append(col.r.ToString("R", CultureInfo.InvariantCulture))
                                  .Append(',').Append(col.g.ToString("R", CultureInfo.InvariantCulture))
                                  .Append(',').Append(col.b.ToString("R", CultureInfo.InvariantCulture))
                                  .Append(',').Append(col.a.ToString("R", CultureInfo.InvariantCulture));
                            }
                        }
                        sb.Append(';');
                    }
                }
            }
            catch
            {
            }

            sb.Append("|ABMX:");
            KitbashAdapter.Fingerprint(chaCtrl, sb);
            AbmxAdapter.AppendFingerprint(chaCtrl, sb);

            sb.Append("|KSOX:");
            SkinOverlayAdapter.AppendFingerprint(chaCtrl, sb);

            sb.Append("|KCOX:");
            ClothesOverlayAdapter.AppendFingerprint(chaCtrl, sb);

            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                var hex = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    hex.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                }
                return hex.ToString();
            }
        }

        private static string GetCoordinateTypeName(int coordinateType)
        {
            if (Enum.IsDefined(typeof(ChaFileDefine.CoordinateType), coordinateType))
            {
                return ((ChaFileDefine.CoordinateType)coordinateType).ToString();
            }
            return "Unknown_" + coordinateType.ToString(CultureInfo.InvariantCulture);
        }

        private List<KeyValuePair<string, object>> BuildOkResponse(string requestId, object data)
        {
            var resp = MiniJson.NewObject();
            MiniJson.Add(resp, "ok", true);
            MiniJson.Add(resp, "session_id", _sessionId);
            MiniJson.Add(resp, "request_id", requestId);
            MiniJson.Add(resp, "data", data);
            MiniJson.Add(resp, "error_code", null);
            MiniJson.Add(resp, "error", null);
            return resp;
        }

        private List<KeyValuePair<string, object>> BuildErrorResponse(string requestId, string errorCode, string message)
        {
            var resp = MiniJson.NewObject();
            MiniJson.Add(resp, "ok", false);
            MiniJson.Add(resp, "session_id", _sessionId);
            MiniJson.Add(resp, "request_id", requestId);
            MiniJson.Add(resp, "data", null);
            MiniJson.Add(resp, "error_code", errorCode);
            MiniJson.Add(resp, "error", message);
            return resp;
        }

        private void WriteBridgeDescriptor()
        {
            var desc = MiniJson.NewObject();
            MiniJson.Add(desc, "session_id", _sessionId);
            MiniJson.Add(desc, "pid", _pid);
            MiniJson.Add(desc, "process_name", "Koikatu");
            MiniJson.Add(desc, "plugin_guid", PluginGuid);
            MiniJson.Add(desc, "plugin_version", PluginVersion);
            MiniJson.Add(desc, "protocol_version", ProtocolVersion);
            MiniJson.Add(desc, "mode", BridgeMode);
            MiniJson.Add(desc, "unity_version", Application.unityVersion);
            MiniJson.Add(desc, "started_utc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            AtomicWriteUtf8(_bridgeInfoPath, MiniJson.Serialize(desc));
        }

        private void CleanupBridgeDescriptor()
        {
            if (!_active || string.IsNullOrEmpty(_bridgeInfoPath)) return;
            try
            {
                if (File.Exists(_bridgeInfoPath))
                {
                    File.Delete(_bridgeInfoPath);
                }
            }
            catch
            {
            }
        }

        private static void AtomicWriteUtf8(string finalPath, string content)
        {
            string tmpPath = finalPath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            File.WriteAllText(tmpPath, content, new UTF8Encoding(false));
            if (File.Exists(finalPath))
            {
                File.Replace(tmpPath, finalPath, null);
            }
            else
            {
                File.Move(tmpPath, finalPath);
            }
        }
    }
}
