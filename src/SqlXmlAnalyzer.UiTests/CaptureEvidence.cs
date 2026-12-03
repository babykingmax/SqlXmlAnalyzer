using System.Buffers.Binary;
using System.Drawing.Imaging;
using System.Text.Json;

namespace SqlXmlAnalyzer.UiTests;

public sealed record CaptureEvidence
{
    public int SchemaVersion { get; init; } = 2;
    public string CaptureId { get; init; } = "";
    public int Sequence { get; init; }
    public string RunId { get; init; } = "";
    public string CaseId { get; init; } = "";
    public string AppManifestSHA256 { get; init; } = "";
    public string ProbeManifestSHA256 { get; init; } = "";
    public string Kind { get; init; } = "";
    public CaptureIdentity Identity { get; init; } = new(0, 0, 0);
    public long OperationQpcTicks { get; init; }
    public DateTimeOffset StartedUtc { get; init; }
    public DateTimeOffset DeadlineUtc { get; init; }
    public DateTimeOffset? CompletedUtc { get; init; }
    public DateTimeOffset? PublishedUtc { get; init; }
    public string Status { get; init; } = "PENDING";
    public string? Failure { get; init; }
    public string Image { get; init; } = "";
    public string ImageSHA256 { get; init; } = "";
    public long ImageBytes { get; init; }
    public string Sidecar { get; init; } = "";
    public string SidecarSHA256 { get; init; } = "";
    public long SidecarBytes { get; init; }
    public string StateEvidence { get; init; } = "";
    public string StateEvidenceSHA256 { get; init; } = "";
    public long StateEvidenceBytes { get; init; }
    public string ReviewTemplate { get; init; } = "";
    public string ReviewTemplateSHA256 { get; init; } = "";
    public long ReviewTemplateBytes { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string ColorState { get; init; } = "UNKNOWN";
}

public sealed record CaptureAttempt(CaptureEvidence Record);
public sealed record CaptureState(int SchemaVersion, string RunId, string CaseId, string CaptureId, int Sequence,
    string AppManifestSHA256, string ProbeManifestSHA256, CaptureIdentity Identity, string Kind,
    long OperationQpcTicks, DateTimeOffset RecordedUtc, JsonElement Snapshot);
public sealed record CaptureSidecar(int SchemaVersion, string RunId, string CaseId, string CaptureId, int Sequence,
    string AppManifestSHA256, string ProbeManifestSHA256, CaptureIdentity Identity, string Kind,
    long OperationQpcTicks, DateTimeOffset StartedUtc, DateTimeOffset CompletedUtc,
    string Image, string ImageSHA256, int Width, int Height, string StateEvidence, string StateEvidenceSHA256,
    string ColorState, JsonElement Metadata);

// The ledger in results.json references four immutable files. None of those files
// hashes results.json or a later file, so normal checkpoints cannot invalidate it.
public static class CaptureEvidenceStore
{
    public const string DesktopKind = "Graphics.CopyFromScreen desktop pixels";

    public static CaptureAttempt Begin(EvidenceBundle evidence, string imagePath, string kind,
        CaptureIdentity identity, long operationQpcTicks)
    {
        if (evidence.Result.EvidenceSchemaVersion != 2) throw new InvalidDataException("CAPTURE_SCHEMA_REQUIRED");
        if (string.IsNullOrWhiteSpace(evidence.Result.RunId) || string.IsNullOrWhiteSpace(evidence.Result.CaseId)
            || string.IsNullOrWhiteSpace(evidence.Result.AppManifestSHA256) || string.IsNullOrWhiteSpace(evidence.Result.ProbeManifestSHA256)
            || identity.ProcessId <= 0 || identity.ProcessStartTicks <= 0 || identity.Hwnd == 0 || operationQpcTicks < 0)
            throw new InvalidDataException("CAPTURE_IDENTITY_REQUIRED");
        if (kind != WindowFrameCapture.Kind && kind != DesktopKind) throw new InvalidDataException("CAPTURE_KIND_UNSUPPORTED");
        string fullImage = Path.GetFullPath(imagePath);
        string image = Path.GetRelativePath(evidence.DirectoryPath, fullImage).Replace('\\', '/');
        if (!image.StartsWith("screenshots/", StringComparison.Ordinal) || image[12..].Contains('/')
            || !image.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            || !Resolve(evidence.DirectoryPath, image).Equals(fullImage, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("CAPTURE_IMAGE_PATH");
        lock (evidence.Result.Captures)
        {
            if (evidence.Result.Captures.Any(item => item.Image.Equals(image, StringComparison.OrdinalIgnoreCase)) || File.Exists(fullImage))
                throw new InvalidDataException("CAPTURE_IMAGE_ALREADY_REGISTERED");
            int sequence = evidence.Result.Captures.Count + 1;
            string id = sequence.ToString("000") + "-" + Guid.NewGuid().ToString("N");
            DateTimeOffset started = DateTimeOffset.UtcNow;
            DateTimeOffset deadline = RunDeadline.Min(RunDeadline.Current, started.AddSeconds(12));
            if (StepDeadline.Current is { } step) deadline = RunDeadline.Min(deadline, step.DeadlineUtc);
            var record = new CaptureEvidence
            {
                CaptureId = id, Sequence = sequence, RunId = evidence.Result.RunId, CaseId = evidence.Result.CaseId,
                AppManifestSHA256 = evidence.Result.AppManifestSHA256!, ProbeManifestSHA256 = evidence.Result.ProbeManifestSHA256!,
                Kind = kind, Identity = identity, OperationQpcTicks = operationQpcTicks, StartedUtc = started, DeadlineUtc = deadline,
                Image = image, Sidecar = image + ".json", StateEvidence = "uia/capture-" + id + ".json", ReviewTemplate = image + ".review.json"
            };
            foreach (string path in new[] { record.Sidecar, record.StateEvidence, record.ReviewTemplate })
                if (File.Exists(Resolve(evidence.DirectoryPath, path))) throw new InvalidDataException("CAPTURE_SIDECAR_EXISTS");
            evidence.Result.Captures.Add(record);
            evidence.Checkpoint();
            return new(record);
        }
    }

    public static CaptureEvidence Complete(EvidenceBundle evidence, CaptureAttempt attempt, object captureMetadata,
        object stateSnapshot, string colorState)
    {
        lock (evidence.Result.Captures)
        {
            int index = PendingIndex(evidence, attempt);
            var record = attempt.Record;
            CheckDeadline(record);
            string imagePath = Resolve(evidence.DirectoryPath, record.Image);
            Size size = DecodePng(imagePath);
            string imageHash = EvidenceBundle.Hash(imagePath);
            var metadata = JsonSerializer.SerializeToElement(captureMetadata, EvidenceBundle.Json);
            ValidateMetadata(record, metadata, imageHash, size);
            var snapshot = JsonSerializer.SerializeToElement(stateSnapshot, EvidenceBundle.Json);
            if (snapshot.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) throw new InvalidDataException("CAPTURE_STATE_MISSING");
            DateTimeOffset completed = DateTimeOffset.UtcNow;
            var state = new CaptureState(2, record.RunId, record.CaseId, record.CaptureId, record.Sequence,
                record.AppManifestSHA256, record.ProbeManifestSHA256, record.Identity, record.Kind, record.OperationQpcTicks, completed, snapshot);
            CheckDeadline(record);
            WriteNew(Resolve(evidence.DirectoryPath, record.StateEvidence), state);
            string stateHash = EvidenceBundle.Hash(Resolve(evidence.DirectoryPath, record.StateEvidence));
            var sidecar = new CaptureSidecar(2, record.RunId, record.CaseId, record.CaptureId, record.Sequence,
                record.AppManifestSHA256, record.ProbeManifestSHA256, record.Identity, record.Kind, record.OperationQpcTicks,
                record.StartedUtc, completed, record.Image, imageHash, size.Width, size.Height, record.StateEvidence, stateHash, colorState, metadata);
            CheckDeadline(record);
            WriteNew(Resolve(evidence.DirectoryPath, record.Sidecar), sidecar);
            string sidecarHash = EvidenceBundle.Hash(Resolve(evidence.DirectoryPath, record.Sidecar));
            var pending = VisualReview.Pending(new(record.RunId, record.AppManifestSHA256, record.ProbeManifestSHA256, imageHash),
                Path.GetFileName(record.Image), record.StateEvidence, colorState) with
            {
                EvidenceSchemaVersion = 2, CaseId = record.CaseId, CaptureId = record.CaptureId, CaptureKind = record.Kind,
                StateEvidenceSHA256 = stateHash, CaptureSidecarSHA256 = sidecarHash
            };
            CheckDeadline(record);
            WriteNew(Resolve(evidence.DirectoryPath, record.ReviewTemplate), pending);
            var complete = record with
            {
                Status = "PASS", CompletedUtc = completed, Width = size.Width, Height = size.Height, ColorState = colorState,
                ImageSHA256 = imageHash, StateEvidenceSHA256 = stateHash, SidecarSHA256 = sidecarHash,
                ReviewTemplateSHA256 = EvidenceBundle.Hash(Resolve(evidence.DirectoryPath, record.ReviewTemplate)),
                ImageBytes = new FileInfo(imagePath).Length, StateEvidenceBytes = new FileInfo(Resolve(evidence.DirectoryPath, record.StateEvidence)).Length,
                SidecarBytes = new FileInfo(Resolve(evidence.DirectoryPath, record.Sidecar)).Length,
                ReviewTemplateBytes = new FileInfo(Resolve(evidence.DirectoryPath, record.ReviewTemplate)).Length
            };
            complete = complete with { PublishedUtc = CheckDeadline(record) };
            evidence.Result.Captures[index] = complete;
            try { evidence.Checkpoint(); }
            catch { evidence.Result.Captures[index] = record; throw; }
            return complete;
        }
    }

    public static void Fail(EvidenceBundle evidence, CaptureAttempt attempt, Exception error)
    {
        lock (evidence.Result.Captures)
        {
            int index = PendingIndex(evidence, attempt);
            string status = error is ProbeIssue issue && issue.Outcome == "BLOCKED" ? "BLOCKED" : "FAIL";
            evidence.Result.Captures[index] = attempt.Record with
            {
                Status = status, CompletedUtc = DateTimeOffset.UtcNow,
                Failure = error.GetType().Name + ": " + error.Message
            };
            evidence.Checkpoint();
        }
    }

    private static int PendingIndex(EvidenceBundle evidence, CaptureAttempt attempt)
    {
        int[] matches = evidence.Result.Captures.Select((item, index) => (item, index))
            .Where(pair => pair.item.CaptureId == attempt.Record.CaptureId).Select(pair => pair.index).ToArray();
        if (matches.Length != 1 || evidence.Result.Captures[matches[0]] != attempt.Record || attempt.Record.Status != "PENDING")
            throw new InvalidDataException("CAPTURE_ATTEMPT_STATE_CHANGED");
        return matches[0];
    }

    private static DateTimeOffset CheckDeadline(CaptureEvidence capture)
    {
        StepDeadline.ThrowIfExpired();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (now >= capture.DeadlineUtc)
            throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "CAPTURE_TIMEOUT: immutable capture deadline elapsed; late publication rejected");
        return now;
    }

    public static void ValidateInventory(string runDirectory, RunResult result)
    {
        if (result.EvidenceSchemaVersion != 2) throw new InvalidDataException("LEGACY_CAPTURE_SCHEMA_UNVERIFIABLE");
        if (result.Captures == null || result.Captures.Count == 0) throw new InvalidDataException("CAPTURE_INVENTORY_EMPTY");
        if (result.Captures.Any(item => item == null) || result.Captures.Select(item => item.CaptureId).Distinct(StringComparer.Ordinal).Count() != result.Captures.Count
            || result.Captures.Select(item => item.Sequence).Order().Where((value, index) => value != index + 1).Any())
            throw new InvalidDataException("CAPTURE_INVENTORY_IDENTITY");
        var paths = result.Captures.SelectMany(item => new[] { item.Image, item.Sidecar, item.StateEvidence, item.ReviewTemplate }).ToArray();
        if (paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length) throw new InvalidDataException("CAPTURE_INVENTORY_DUPLICATE_PATH");
        foreach (string path in paths) _ = Resolve(runDirectory, path);
        string screenshots = Path.Combine(runDirectory, "screenshots");
        string[] images = Directory.Exists(screenshots)
            ? Directory.EnumerateFiles(screenshots, "*", SearchOption.TopDirectoryOnly).Where(path => Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
                .Select(path => Path.GetRelativePath(runDirectory, path).Replace('\\', '/')).ToArray() : [];
        if (images.Any(image => !result.Captures.Any(item => item.Image.Equals(image, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("UNREGISTERED_CAPTURE_IMAGE");
        foreach (var capture in result.Captures)
        {
            ValidateIdentity(result, capture);
            if (capture.Status == "PASS")
                foreach (string path in new[] { capture.Image, capture.Sidecar, capture.StateEvidence, capture.ReviewTemplate })
                    if (!File.Exists(Resolve(runDirectory, path))) throw new InvalidDataException("REGISTERED_CAPTURE_FILE_MISSING: " + path);
        }
    }

    public static void ValidateCapture(string runDirectory, RunResult result, CaptureEvidence capture)
    {
        if (result.EvidenceSchemaVersion != 2) throw new InvalidDataException("LEGACY_CAPTURE_SCHEMA_UNVERIFIABLE");
        ValidateIdentity(result, capture);
        if (capture.Status != "PASS" || capture.CompletedUtc == null || capture.CompletedUtc < capture.StartedUtc
            || capture.PublishedUtc == null || capture.PublishedUtc < capture.CompletedUtc || capture.PublishedUtc >= capture.DeadlineUtc
            || capture.DeadlineUtc <= capture.StartedUtc || capture.DeadlineUtc > capture.StartedUtc.AddSeconds(12)
            || capture.Width <= 0 || capture.Height <= 0) throw new InvalidDataException("CAPTURE_NOT_COMPLETED");
        foreach (var (path, hash, bytes) in new[] { (capture.Image, capture.ImageSHA256, capture.ImageBytes), (capture.Sidecar, capture.SidecarSHA256, capture.SidecarBytes),
                     (capture.StateEvidence, capture.StateEvidenceSHA256, capture.StateEvidenceBytes), (capture.ReviewTemplate, capture.ReviewTemplateSHA256, capture.ReviewTemplateBytes) })
            if (string.IsNullOrWhiteSpace(hash) || !File.Exists(Resolve(runDirectory, path)) || new FileInfo(Resolve(runDirectory, path)).Length != bytes
                || EvidenceBundle.Hash(Resolve(runDirectory, path)) != hash)
                throw new InvalidDataException("CAPTURE_FILE_HASH_MISMATCH: " + path);
        Size size = DecodePng(Resolve(runDirectory, capture.Image));
        if (size.Width != capture.Width || size.Height != capture.Height) throw new InvalidDataException("CAPTURE_IMAGE_DIMENSIONS");
        var state = Read<CaptureState>(Resolve(runDirectory, capture.StateEvidence));
        if (state.SchemaVersion != 2 || state.RunId != result.RunId || state.CaseId != result.CaseId || state.CaptureId != capture.CaptureId
            || state.Sequence != capture.Sequence || state.Identity != capture.Identity || state.Kind != capture.Kind
            || state.AppManifestSHA256 != capture.AppManifestSHA256 || state.ProbeManifestSHA256 != capture.ProbeManifestSHA256
            || state.OperationQpcTicks != capture.OperationQpcTicks || state.RecordedUtc != capture.CompletedUtc
            || state.Snapshot.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            throw new InvalidDataException("CAPTURE_STATE_IDENTITY_MISMATCH");
        var sidecar = Read<CaptureSidecar>(Resolve(runDirectory, capture.Sidecar));
        if (sidecar.SchemaVersion != 2 || sidecar.RunId != result.RunId || sidecar.CaseId != result.CaseId || sidecar.CaptureId != capture.CaptureId
            || sidecar.Sequence != capture.Sequence || sidecar.Identity != capture.Identity || sidecar.Kind != capture.Kind
            || sidecar.AppManifestSHA256 != capture.AppManifestSHA256 || sidecar.ProbeManifestSHA256 != capture.ProbeManifestSHA256
            || sidecar.OperationQpcTicks != capture.OperationQpcTicks || sidecar.StartedUtc != capture.StartedUtc || sidecar.CompletedUtc != capture.CompletedUtc
            || sidecar.Image != capture.Image || sidecar.ImageSHA256 != capture.ImageSHA256 || sidecar.Width != capture.Width || sidecar.Height != capture.Height
            || sidecar.StateEvidence != capture.StateEvidence || sidecar.StateEvidenceSHA256 != capture.StateEvidenceSHA256 || sidecar.ColorState != capture.ColorState)
            throw new InvalidDataException("CAPTURE_SIDECAR_IDENTITY_MISMATCH");
        ValidateMetadata(capture, sidecar.Metadata, capture.ImageSHA256, size);
        var pending = Read<VisualObservation>(Resolve(runDirectory, capture.ReviewTemplate));
        if (!ReviewMatches(capture, pending)) throw new InvalidDataException("CAPTURE_REVIEW_TEMPLATE_MISMATCH");
    }

    public static bool ReviewMatches(CaptureEvidence capture, VisualObservation review) =>
        review.EvidenceSchemaVersion == 2 && review.CaseId == capture.CaseId && review.CaptureId == capture.CaptureId
        && review.CaptureKind == capture.Kind && review.Image == Path.GetFileName(capture.Image)
        && review.StateEvidence == capture.StateEvidence && review.StateEvidenceSHA256 == capture.StateEvidenceSHA256
        && review.CaptureSidecarSHA256 == capture.SidecarSHA256 && review.ColorState == capture.ColorState
        && review.Identity == new VisualIdentity(capture.RunId, capture.AppManifestSHA256, capture.ProbeManifestSHA256, capture.ImageSHA256);

    private static void ValidateIdentity(RunResult result, CaptureEvidence capture)
    {
        if (capture.SchemaVersion != 2 || string.IsNullOrWhiteSpace(capture.CaptureId) || capture.Sequence <= 0
            || capture.RunId != result.RunId || capture.CaseId != result.CaseId
            || capture.AppManifestSHA256 != result.AppManifestSHA256 || capture.ProbeManifestSHA256 != result.ProbeManifestSHA256
            || capture.Identity == null || capture.Identity.ProcessId <= 0 || capture.Identity.ProcessStartTicks <= 0 || capture.Identity.Hwnd == 0
            || string.IsNullOrWhiteSpace(capture.Image) || string.IsNullOrWhiteSpace(capture.Sidecar) || string.IsNullOrWhiteSpace(capture.StateEvidence)
            || string.IsNullOrWhiteSpace(capture.ReviewTemplate) || capture.Status is not ("PENDING" or "PASS" or "FAIL" or "BLOCKED")
            || capture.Kind != WindowFrameCapture.Kind && capture.Kind != DesktopKind)
            throw new InvalidDataException("CAPTURE_IDENTITY_MISMATCH");
    }

    private static void ValidateMetadata(CaptureEvidence capture, JsonElement metadata, string imageHash, Size size)
    {
        try
        {
            var raw = metadata.TryGetProperty("Capture", out var nested) ? nested : metadata;
            if (raw.GetProperty("Path").GetString() != Path.GetFileName(capture.Image) || raw.GetProperty("SHA256").GetString() != imageHash)
                throw new InvalidDataException("CAPTURE_METADATA_IMAGE_MISMATCH");
            if (capture.Kind == WindowFrameCapture.Kind)
            {
                if (raw.GetProperty("Identity").Deserialize<CaptureIdentity>(EvidenceBundle.Json) != capture.Identity
                    || raw.GetProperty("ContentWidth").GetInt32() != size.Width || raw.GetProperty("ContentHeight").GetInt32() != size.Height
                    || raw.GetProperty("OperationQpcTicks").GetInt64() != capture.OperationQpcTicks
                    || raw.GetProperty("FrameQpcTicks").GetInt64() <= capture.OperationQpcTicks
                    || raw.GetProperty("CaptureKind").GetString() != capture.Kind)
                    throw new InvalidDataException("CAPTURE_METADATA_FRAME_MISMATCH");
            }
            else
            {
                var crop = raw.GetProperty("CropPixels");
                if (metadata.GetProperty("IdentityAfter").Deserialize<CaptureIdentity>(EvidenceBundle.Json) != capture.Identity
                    || raw.GetProperty("TargetPid").GetInt32() != capture.Identity.ProcessId
                    || crop.GetProperty("Width").GetInt32() != size.Width || crop.GetProperty("Height").GetInt32() != size.Height
                    || raw.GetProperty("CaptureKind").GetString() != capture.Kind)
                    throw new InvalidDataException("CAPTURE_METADATA_DESKTOP_MISMATCH");
            }
        }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or FormatException or JsonException)
        { throw new InvalidDataException("CAPTURE_METADATA_INVALID", error); }
    }

    public static string Resolve(string runDirectory, string relative)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runDirectory));
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) throw new InvalidDataException("CAPTURE_PATH_INVALID");
        string path = Path.GetFullPath(Path.Combine(root, relative));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("CAPTURE_PATH_ESCAPES_RUN");
        return path;
    }

    private static T Read<T>(string path) where T : class => JsonSerializer.Deserialize<T>(File.ReadAllText(path), EvidenceBundle.Json)
        ?? throw new InvalidDataException("CAPTURE_JSON_EMPTY");

    private static void WriteNew(string path, object value)
    {
        string temporary = path + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, value, EvidenceBundle.Json);
            File.Move(temporary, path, overwrite: false);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static Size DecodePng(string path)
    {
        // GDI+ may accept an absent IEND. Validate every PNG chunk and its CRC before
        // forcing the decoder to materialize all pixels.
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[8];
        stream.ReadExactly(header);
        if (!header.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) throw new InvalidDataException("CAPTURE_PNG_SIGNATURE");
        bool first = true, data = false, ended = false;
        byte[] buffer = new byte[65536];
        while (stream.Position < stream.Length)
        {
            stream.ReadExactly(header);
            uint length = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            if (length > stream.Length - stream.Position - 4) throw new InvalidDataException("CAPTURE_PNG_TRUNCATED");
            string kind = System.Text.Encoding.ASCII.GetString(header[4..]);
            if (first && (kind != "IHDR" || length != 13)) throw new InvalidDataException("CAPTURE_PNG_IHDR");
            first = false;
            uint crc = uint.MaxValue;
            foreach (byte value in header[4..]) crc = CrcTable[(crc ^ value) & 255] ^ (crc >> 8);
            uint remaining = length;
            while (remaining > 0)
            {
                int count = (int)Math.Min((uint)buffer.Length, remaining);
                stream.ReadExactly(buffer.AsSpan(0, count));
                for (int i = 0; i < count; i++) crc = CrcTable[(crc ^ buffer[i]) & 255] ^ (crc >> 8);
                remaining -= (uint)count;
            }
            stream.ReadExactly(header[..4]);
            if ((crc ^ uint.MaxValue) != BinaryPrimitives.ReadUInt32BigEndian(header[..4])) throw new InvalidDataException("CAPTURE_PNG_CRC");
            data |= kind == "IDAT";
            if (kind != "IEND") continue;
            if (length != 0 || !data || stream.Position != stream.Length) throw new InvalidDataException("CAPTURE_PNG_END");
            ended = true;
            break;
        }
        if (!ended) throw new InvalidDataException("CAPTURE_PNG_INCOMPLETE");
        stream.Position = 0;
        try
        {
            using var decoded = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
            using var pixels = new Bitmap(decoded.Width, decoded.Height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(pixels)) graphics.DrawImageUnscaled(decoded, 0, 0);
            return pixels.Size;
        }
        catch (Exception error) when (error is ArgumentException or System.Runtime.InteropServices.ExternalException)
        { throw new InvalidDataException("CAPTURE_PNG_DECODE", error); }
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(value =>
    {
        uint crc = (uint)value;
        for (int bit = 0; bit < 8; bit++) crc = (crc & 1) == 0 ? crc >> 1 : 0xedb88320u ^ (crc >> 1);
        return crc;
    }).ToArray();
}
