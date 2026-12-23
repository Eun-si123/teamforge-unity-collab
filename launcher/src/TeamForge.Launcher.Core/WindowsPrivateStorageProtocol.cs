using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TeamForge.Launcher.Core;

// Private parent/child stdio protocol, never a public listener. One bound
// existing owner-private root per process; monotonically ordered requests.
// The binary frame bounds allocations before JSON or base64 decoding.
// No deletion, replacement, authority approval, arbitrary commands or paths
// outside the bound root. Host runtime packaging is separate from this proof.
internal static class WindowsPrivateStorageProtocol
{
    private const int Version = 1;
    private const int MaximumFrameBytes = 24 * 1024 * 1024;
    private const int MaximumPathChars = 32767;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static int Run(Stream input, Stream output)
    {
        if (!OperatingSystem.IsWindows()) return 2;
        try { return RunWindows(input, output); }
        catch (IOException) { return 3; }
        catch (InvalidDataException) { return 3; }
        catch (JsonException) { return 3; }
        catch (DecoderFallbackException) { return 3; }
    }

    [SupportedOSPlatform("windows")]
    private static int RunWindows(Stream input, Stream output)
    {
        WindowsPrivateStorage.PrepareLease? prepareLease = null;
        try { return RunWindowsSession(input, output, ref prepareLease); }
        finally { prepareLease?.Dispose(); }
    }

    [SupportedOSPlatform("windows")]
    private static int RunWindowsSession(Stream input, Stream output, ref WindowsPrivateStorage.PrepareLease? prepareLease)
    {
        string? root = null;
        string? managedGenerationStage = null;
        bool managedGenerationWritable = false;
        bool fixedOperationOnly = false;
        WindowsPrivateStorage.RootIdentity pin = default;
        int lastId = 0;
        while (true)
        {
            byte[]? frame = ReadFrame(input);
            if (frame is null) return 0;
            // Reject invalid UTF-8 rather than letting a decoder replace bytes.
            _ = StrictUtf8.GetCharCount(frame);
            using var document = JsonDocument.Parse(frame, new JsonDocumentOptions { MaxDepth = 8 });
            Dictionary<string, JsonElement> fields = Properties(document.RootElement);
            int id = Integer(fields, "id", 1, int.MaxValue);
            if (lastId == int.MaxValue || id != lastId + 1 || Integer(fields, "v", Version, Version) != Version)
                throw new InvalidDataException("Invalid private storage request ordering.");
            lastId = id;
            string operation = String(fields, "op", 32);
            try
            {
                object result;
                if (operation == "bind")
                {
                    Exact(fields, "v", "id", "op", "root");
                    if (root is not null) throw new InvalidDataException("Private storage already bound.");
                    string candidate = String(fields, "root", MaximumPathChars);
                    pin = WindowsPrivateStorage.InspectPrivateRoot(candidate);
                    root = candidate;
                    result = new { state = "bound" };
                }
                else if (operation == "bindVerifiedRoot")
                {
                    Exact(fields,"v","id","op","root","volume","index");
                    if (root is not null) throw new InvalidDataException("Private storage already bound.");
                    string candidate = String(fields,"root",MaximumPathChars);
                    var expected = ParseRootIdentity(fields);
                    var actual = WindowsPrivateStorage.InspectPrivateRoot(candidate);
                    if (actual != expected) throw new InvalidDataException("Verified private root changed.");
                    pin=actual;
                    root=candidate;
                    result=new {state="bound"};
                }
                else if (operation == "bindManagedGeneration")
                {
                    Exact(fields, "v", "id", "op", "managedRoot", "descriptorHash", "create");
                    if (root is not null) throw new InvalidDataException("Private storage already bound.");
                    string descriptorHash = String(fields, "descriptorHash", 64);
                    managedGenerationWritable = Boolean(fields, "create");
                    var generation = WindowsPrivateStorage.EnsureManagedGenerationRoot(
                        String(fields, "managedRoot", MaximumPathChars), descriptorHash, managedGenerationWritable);
                    managedGenerationStage = ".g.tmp";
                    root = generation.Path;
                    pin = generation.Identity;
                    result = new { state = "bound", root, created = generation.Created };
                }
                else if (operation == "inspectZeroWalGeneration")
                {
                    Exact(fields, "v", "id", "op", "managedRoot", "descriptorHash", "successor");
                    if (root is not null) throw new InvalidDataException("Private storage already bound.");
                    root = String(fields, "managedRoot", MaximumPathChars);
                    fixedOperationOnly = true;
                    var observation = WindowsPrivateStorage.InspectZeroWalGeneration(root,
                        String(fields, "descriptorHash", 64), Boolean(fields, "successor"));
                    result = new { state = "observed", rootToken = observation.RootToken,
                        databaseToken = observation.DatabaseToken, databaseLength = observation.DatabaseLength,
                        walToken = observation.WalToken, shmToken = observation.ShmToken };
                }
                else if (operation == "bindManagedRoute")
                {
                    Exact(fields, "v", "id", "op", "managedRoot", "projectUuid", "descriptorHash", "mode");
                    if (root is not null) throw new InvalidDataException("Private storage already bound.");
                    string mode = String(fields, "mode", 8);
                    if (mode is not ("absent" or "existing" or "create")) throw new InvalidDataException("Invalid managed route mode.");
                    var route = WindowsPrivateStorage.EnsureManagedRouteRoot(
                        String(fields, "managedRoot", MaximumPathChars), String(fields, "projectUuid", 36),
                        String(fields, "descriptorHash", 64), mode == "create", mode == "absent");
                    root = route.Path;
                    pin = route.Identity;
                    fixedOperationOnly = true;
                    result = new { state = mode == "absent" ? "absent" : "bound", root, created = route.Created };
                }
                else if (operation is "replaceReviewedPointer" or "replaceReviewedSource" or "validateReviewedPointer" or "validateReviewedSource")
                {
                    // One-shot fixed publication record replacement. A
                    // failure after rename is unconfirmed, so this child
                    // cannot repeat or bind another target in either case.
                    if (root is not null) throw new InvalidDataException("Private storage already bound.");
                    bool pointer = operation is "replaceReviewedPointer" or "validateReviewedPointer";
                    bool validateOnly = operation is "validateReviewedPointer" or "validateReviewedSource";
                    if (pointer) Exact(fields, "v", "id", "op", "managedRoot", "projectUuid", "oldSha256", "data");
                    else Exact(fields, "v", "id", "op", "sourceRoot", "oldSha256", "data");
                    string ordinaryRoot = String(fields, pointer ? "managedRoot" : "sourceRoot", MaximumPathChars);
                    string oldDigest = String(fields, "oldSha256", 64);
                    byte[] replacement = Bytes(fields, maximumBytes: 65_536);
                    root = ordinaryRoot;
                    fixedOperationOnly = true;
                    if (pointer) WindowsPrivateStorage.ReplaceReviewedPublishedPointer(ordinaryRoot,
                        String(fields, "projectUuid", 36), oldDigest, replacement, validateOnly: validateOnly);
                    else WindowsPrivateStorage.ReplaceReviewedSourceDescriptor(ordinaryRoot, oldDigest, replacement, validateOnly: validateOnly);
                    result = new { state = validateOnly ? "validated" : "replaced", sha256 = Convert.ToHexString(SHA256.HashData(replacement)).ToLowerInvariant() };
                }
                else if (operation is "bindAppRoot" or "bindExistingAppRoot")
                {
                    Exact(fields, "v", "id", "op");
                    if (root is not null) throw new InvalidDataException("Private storage already bound.");
                    var privateRoot = WindowsPrivateStorage.EnsureAppPrivateRoot(create: operation == "bindAppRoot");
                    root = privateRoot.Path;
                    pin = privateRoot.Identity;
                    result = new { state = "bound", root, created = privateRoot.Created };
                }
                else
                {
                    if (root is null) throw new InvalidDataException("Private storage not bound.");
                    if (fixedOperationOnly) throw new InvalidDataException("Fixed native operation permits no descendant operations.");
                    if (managedGenerationStage is not null)
                    {
                        // This binding is intentionally narrower than an
                        // app-private slot: only the exact B generation and
                        // its deterministic staging file may be accessed.
                        if (operation is not ("acquirePrepareLease" or "readCheckpointRecord" or "read" or "writeStage" or "sealGeneration") ||
                            (!managedGenerationWritable && operation is not ("readCheckpointRecord" or "read")) ||
                            (operation == "readCheckpointRecord" && String(fields, "record", 16) != "generation") ||
                            (operation is "read" or "writeStage" or "sealGeneration" &&
                             String(fields, "path", MaximumPathChars) != managedGenerationStage) ||
                            (operation is "writeStage" or "sealGeneration" && prepareLease is null))
                            throw new InvalidDataException("Managed generation operation is outside its fixed target.");
                    }
                    // Hash operations derive their own fixed private layout;
                    // every other operation must name a relative target.
                    string target = operation is "putChunk" or "readChunk" or "acquirePrepareLease" or "readCheckpointRecord" ? root : Target(root, String(fields, "path", MaximumPathChars));
                    switch (operation)
                    {
                        case "acquirePrepareLease":
                            Exact(fields, "v", "id", "op");
                            if (prepareLease is not null) throw new InvalidDataException("Private prepare lease already held.");
                            prepareLease = WindowsPrivateStorage.AcquirePrepareLease(root, pin);
                            result = new { state = "acquired" };
                            break;
                        case "readCheckpointRecord":
                            Exact(fields, "v", "id", "op", "record", "maximumBytes");
                            string record = String(fields, "record", 16);
                            if (record is not ("intent" or "candidate" or "generation")) throw new InvalidDataException("Invalid private record kind.");
                            int maximumRecord = Integer(fields, "maximumBytes", 1, WindowsPrivateStorage.MaxRecordBytes);
                            byte[]? optionalRecord = record == "generation"
                                ? WindowsPrivateStorage.ReadGenerationRecord(root, maximumRecord, pin)
                                : WindowsPrivateStorage.ReadCheckpointRecord(root, record == "intent", maximumRecord, pin);
                            result = new { state = optionalRecord is null ? "missing" : "read",
                                data = optionalRecord is null ? "" : Convert.ToBase64String(optionalRecord) };
                            break;
                        case "writePrepareIntent":
                        case "sealPrepareIntent":
                            if (prepareLease is null || !string.Equals(Path.GetDirectoryName(target), root, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("Private prepare lease required.");
                            if (operation == "writePrepareIntent")
                            {
                                Exact(fields, "v", "id", "op", "path", "data");
                                WindowsPrivateStorage.WritePrepareIntent(root, target, Bytes(fields), pin);
                                result = new { state = "staged" };
                            }
                            else
                            {
                                Exact(fields, "v", "id", "op", "path", "data", "recover");
                                var outcome = WindowsPrivateStorage.SealPrepareIntent(root, target, Bytes(fields), Boolean(fields, "recover"), pin);
                                result = new { state = outcome == WindowsPrivateStorage.SealResult.Sealed ? "sealed" : "alreadySealed" };
                            }
                            break;
                        case "read":
                            Exact(fields, "v", "id", "op", "path", "maximumBytes");
                            var data = WindowsPrivateStorage.ReadAllBytes(root, target,
                                Integer(fields, "maximumBytes", 1, WindowsPrivateStorage.MaxRecordBytes), pin);
                            result = new { state = "read", data = Convert.ToBase64String(data) };
                            break;
                        case "createDirectory":
                            Exact(fields, "v", "id", "op", "path");
                            WindowsPrivateStorage.CreateNewPrivateDirectory(root, target, pin);
                            result = new { state = "created" };
                            break;
                        case "inspectDirectory":
                        case "ensureDirectory":
                            Exact(fields,"v","id","op","path");
                            var opened = WindowsPrivateStorage.OpenPrivateDirectory(root,target,operation=="ensureDirectory",pin);
                            result = new {state="directory",created=opened.Created,
                                volume=opened.Identity.Volume.ToString("x8",CultureInfo.InvariantCulture),
                                index=opened.Identity.Index.ToString("x16",CultureInfo.InvariantCulture)};
                            break;
                        case "putChunk":
                            Exact(fields, "v", "id", "op", "hash", "data");
                            bool stored = WindowsPrivateStorage.PutChunk(root, String(fields, "hash", 64), Bytes(fields), pin);
                            result = new { state = stored ? "stored" : "alreadyStored" };
                            break;
                        case "readChunk":
                            Exact(fields, "v", "id", "op", "hash", "expectedSize");
                            byte[] chunk = WindowsPrivateStorage.ReadChunk(root, String(fields, "hash", 64),
                                Integer(fields, "expectedSize", 1, WindowsPrivateStorage.MaxChunkBytes), pin);
                            result = new { state = "read", data = Convert.ToBase64String(chunk) };
                            break;
                        case "writeStage":
                            Exact(fields, "v", "id", "op", "path", "data");
                            if (managedGenerationStage is null) WindowsPrivateStorage.WriteNewStagedRecord(root, target, Bytes(fields), pin);
                            else WindowsPrivateStorage.WriteManagedGenerationStage(root, target, Bytes(fields), pin);
                            result = new { state = "staged" };
                            break;
                        case "reserveGenerationScratch":
                            Exact(fields, "v", "id", "op", "path");
                            WindowsPrivateStorage.ReserveGenerationScratch(root, target, pin);
                            result = new { state = "reserved" };
                            break;
                        case "sealGeneration":
                            if (prepareLease is null || !string.Equals(Path.GetDirectoryName(target), root, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("Private generation prepare lease required.");
                            Exact(fields, "v", "id", "op", "path", "data", "recover");
                            var sealedGeneration = managedGenerationStage is null
                                ? WindowsPrivateStorage.SealGenerationRecord(root, target, Bytes(fields), Boolean(fields,"recover"), pin)
                                : WindowsPrivateStorage.SealManagedGenerationRecord(root, target, Bytes(fields), Boolean(fields,"recover"), pin);
                            result = new { state = sealedGeneration == WindowsPrivateStorage.SealResult.Sealed ? "sealed" : "alreadySealed" };
                            break;
                        case "seal":
                            Exact(fields, "v", "id", "op", "path", "data", "recover");
                            bool recover = Boolean(fields, "recover");
                            var sealedRecord = WindowsPrivateStorage.SealCandidateRecord(root, target, Bytes(fields),
                                recoverAfterInterruption: recover, expectedRoot: pin);
                            result = new { state = sealedRecord == WindowsPrivateStorage.SealResult.Sealed ? "sealed" : "alreadySealed" };
                            break;
                        default:
                            throw new InvalidDataException("Unknown private storage operation.");
                    }
                }
                WriteFrame(output, new { v = Version, id, ok = true, result });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or ArgumentException or FormatException or OverflowException or NotSupportedException)
            {
                // Do not expose paths, SID or bytes. A failed operation may
                // leave only private staging. The parent must explicitly
                // reconcile uncertain seal outcomes rather than infer success.
                WriteFrame(output, new { v = Version, id, ok = false, error = "private_storage_refused" });
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static WindowsPrivateStorage.RootIdentity ParseRootIdentity(Dictionary<string,JsonElement> fields)
    {
        string volume=String(fields,"volume",8),index=String(fields,"index",16);
        if(volume.Length!=8 || index.Length!=16 ||
            !uint.TryParse(volume,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out uint v) ||
            !ulong.TryParse(index,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out ulong i) || i==0 ||
            volume!=v.ToString("x8",CultureInfo.InvariantCulture) || index!=i.ToString("x16",CultureInfo.InvariantCulture))
            throw new InvalidDataException("Invalid verified private root identity.");
        return new WindowsPrivateStorage.RootIdentity(v,i);
    }

    private static string Target(string root, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Contains('/') || relative.Split('\\').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException("Invalid private storage relative target.");
        return Path.Combine(root, relative);
    }

    private static Dictionary<string, JsonElement> Properties(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Private storage object required.");
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty property in root.EnumerateObject())
            if (!result.TryAdd(property.Name, property.Value))
                throw new InvalidDataException("Duplicate private storage key.");
        return result;
    }

    private static void Exact(Dictionary<string, JsonElement> fields, params string[] keys)
    {
        if (fields.Count != keys.Length || keys.Any(key => !fields.ContainsKey(key)))
            throw new InvalidDataException("Unexpected private storage keys.");
    }

    private static string String(Dictionary<string, JsonElement> fields, string key, int maximum)
    {
        if (!fields.TryGetValue(key, out var item) || item.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Private storage string required.");
        string result = item.GetString()!;
        if (result.Length < 1 || result.Length > maximum || result.IndexOf('\0') >= 0)
            throw new InvalidDataException("Invalid private storage string.");
        return result;
    }

    private static int Integer(Dictionary<string, JsonElement> fields, string key, int minimum, int maximum)
    {
        if (!fields.TryGetValue(key, out var item) || item.ValueKind != JsonValueKind.Number ||
            !item.TryGetInt32(out int value) || value < minimum || value > maximum)
            throw new InvalidDataException("Invalid private storage integer.");
        return value;
    }

    private static bool Boolean(Dictionary<string, JsonElement> fields, string key)
    {
        if (!fields.TryGetValue(key, out var item) || item.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("Private storage boolean required.");
        return item.GetBoolean();
    }

    [SupportedOSPlatform("windows")]
    private static byte[] Bytes(Dictionary<string, JsonElement> fields, int maximumBytes = WindowsPrivateStorage.MaxRecordBytes)
    {
        string encoded = String(fields, "data", ((maximumBytes + 2) / 3) * 4);
        byte[] bytes = Convert.FromBase64String(encoded);
        if (bytes.Length < 1 || bytes.Length > maximumBytes ||
            !string.Equals(Convert.ToBase64String(bytes), encoded, StringComparison.Ordinal))
            throw new InvalidDataException("Noncanonical private storage data.");
        return bytes;
    }

    internal static byte[]? ReadFrame(Stream input)
    {
        Span<byte> header = stackalloc byte[4];
        int first = input.ReadByte();
        if (first < 0) return null;
        header[0] = (byte)first;
        input.ReadExactly(header[1..]);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size < 1 || size > MaximumFrameBytes)
            throw new InvalidDataException("Invalid private storage frame length.");
        byte[] frame = new byte[size];
        input.ReadExactly(frame);
        return frame;
    }

    internal static void WriteFrame(Stream output, object message)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(message);
        if (data.Length < 1 || data.Length > MaximumFrameBytes)
            throw new InvalidDataException("Invalid private storage reply length.");
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, data.Length);
        output.Write(header);
        output.Write(data);
        output.Flush();
    }
}
