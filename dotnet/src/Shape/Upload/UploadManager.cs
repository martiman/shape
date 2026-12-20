using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Shape.Core;

namespace Shape.Upload;

/// <summary>
/// Resolves the configured upload entry, validates the incoming file
/// (size + mime), generates a stable storage key, dispatches to the
/// configured backend, and shapes the JSON response.
///
/// Wire route: <c>POST /upload/&lt;name&gt;</c> with a multipart body
/// containing a single <c>file</c> field.
/// </summary>
public sealed class UploadManager
{
    private readonly Dictionary<string, UploadEntry> _uploads;

    /// <summary>Default upload cap (bytes) when an endpoint sets no explicit MaxSize.</summary>
    private const long DefaultMaxUploadBytes = 10L * 1024 * 1024;

    public UploadManager(Dictionary<string, UploadEntry>? uploads)
    {
        _uploads = uploads ?? new Dictionary<string, UploadEntry>();
    }

    /// <summary>Names of configured upload endpoints (for manifest output).</summary>
    public IReadOnlyList<string> Names() => _uploads.Keys.ToList();

    /// <summary>
    /// Handle a single upload request. Returns the response payload:
    /// <c>{ id, filename, size, mime_type, url }</c>.
    /// </summary>
    public async Task<Dictionary<string, object?>> HandleAsync(
        string name,
        IFormFileCollection files,
        Dictionary<string, object?> authContext)
    {
        if (!_uploads.TryGetValue(name, out var entry))
        {
            throw new ApiException(
                "NOT_FOUND",
                $"Upload endpoint '{name}' is not configured.",
                404,
                null,
                new Dictionary<string, object?>
                {
                    ["expected"] = _uploads.Count == 0
                        ? "No upload endpoints are configured for this app."
                        : "one of: " + string.Join(", ", _uploads.Keys),
                    ["hint"] = "Upload endpoints are declared under ShapeConfig.Uploads[\"<name>\"]."
                });
        }

        AuthorizeRole(entry, authContext);

        var file = ExtractFile(files);
        // SECURITY-REVIEW M5: bound the read so a huge upload can't exhaust
        // memory before the size check. Default cap applies when the endpoint
        // sets no explicit MaxSize.
        var maxBytes = entry.MaxSize > 0 ? entry.MaxSize : DefaultMaxUploadBytes;
        var bytes = await ReadAllBytesAsync(file, maxBytes);
        return Store(entry, bytes, file.FileName, file.ContentType);
    }

    /// <summary>
    /// Store generated content (e.g. a rendered PDF) exactly as if it had been uploaded: the same role gate, size and
    /// mime rules, key generation and sha256. Used by the document archive.
    /// </summary>
    public Dictionary<string, object?> StoreBytes(
        string name, byte[] bytes, string filename, Dictionary<string, object?> authContext)
    {
        var entry = Entry(name)
            ?? throw new ApiException("NOT_FOUND", $"Upload endpoint '{name}' is not configured.", 404);
        AuthorizeRole(entry, authContext);
        return Store(entry, bytes, filename, "");
    }

    private static Dictionary<string, object?> Store(UploadEntry entry, byte[] bytes, string filename, string clientContentType)
    {
        var detectedMime = ValidateFile(filename, clientContentType, bytes, entry);

        // SECURITY-REVIEW M6: the stored extension is derived from the detected
        // MIME, not the client filename — a PNG-content file named "x.html"
        // must not be stored (and later served) as .html.
        var key = GenerateKey(detectedMime);
        var storage = BuildStorage(entry);
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var url = storage.Put(key, bytes, detectedMime);

        return new Dictionary<string, object?>
        {
            ["id"] = key,
            ["filename"] = filename,
            ["size"] = bytes.LongLength,
            ["mime_type"] = detectedMime,
            ["sha256"] = sha256,
            // Private attachments are never served statically: no URL is exposed,
            // the file is fetched through GET /files/<name>/<id>.
            ["url"] = entry.Attachments != null ? null : url
        };
    }

    /// <summary>The configured upload entry, or <c>null</c>.</summary>
    public UploadEntry? Entry(string name) => _uploads.TryGetValue(name, out var e) ? e : null;

    /// <summary>Storage backend of an upload entry (used by the attachment service).</summary>
    public IStorage StorageFor(string name)
    {
        var entry = Entry(name)
            ?? throw new ApiException("NOT_FOUND", $"Upload endpoint '{name}' is not configured.", 404);
        return BuildStorage(entry);
    }

    /// <summary>Role gate of an upload endpoint.</summary>
    public void Authorize(string name, Dictionary<string, object?> authContext)
    {
        var entry = Entry(name)
            ?? throw new ApiException("NOT_FOUND", $"Upload endpoint '{name}' is not configured.", 404);
        AuthorizeRole(entry, authContext);
    }

    // ── Internals ─────────────────────────────────────────────────────

    private static void AuthorizeRole(UploadEntry entry, Dictionary<string, object?> authContext)
    {
        var allowed = entry.Roles;
        if (allowed == null || allowed.Count == 0)
            return; // public upload endpoint

        var role = authContext.TryGetValue("role", out var r) ? r?.ToString() ?? "" : "";
        if (string.IsNullOrEmpty(role) || !allowed.Contains(role))
        {
            throw new ApiException(
                "AUTH_FORBIDDEN",
                "Current role is not allowed for this upload endpoint.",
                403,
                null,
                new Dictionary<string, object?>
                {
                    ["expected"] = new Dictionary<string, object?> { ["role"] = "one of: " + string.Join(", ", allowed) },
                    ["hint"] = role.Length == 0
                        ? "Authenticate first via POST {op:'auth.token'} and pass the access token as Authorization: Bearer <token>."
                        : $"Your role '{role}' cannot use this upload endpoint."
                });
        }
    }

    private static IFormFile ExtractFile(IFormFileCollection files)
    {
        if (files.Count == 0)
        {
            throw new ApiException(
                "UPLOAD_VALIDATION_ERROR",
                "No file uploaded. Send a multipart/form-data request with a 'file' field.",
                400,
                null,
                new Dictionary<string, object?>
                {
                    ["expected"] = "multipart/form-data body with a single 'file' field",
                    ["hint"] = "Use Content-Type: multipart/form-data and attach the file under the 'file' form name."
                });
        }

        // Documented convention: 'file' field. Fall back to the only file when
        // a single field is present (common with <input name="cover">).
        var picked = files.GetFile("file") ?? (files.Count == 1 ? files[0] : null);
        if (picked == null)
        {
            throw new ApiException(
                "UPLOAD_VALIDATION_ERROR",
                "Multi-file uploads are not supported in v1; send a single file under the 'file' form name.",
                400);
        }
        return picked;
    }

    private static async Task<byte[]> ReadAllBytesAsync(IFormFile file, long maxBytes)
    {
        await using var stream = file.OpenReadStream();
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            if (ms.Length + read > maxBytes)
            {
                var maxKb = (maxBytes + 1023) / 1024;
                throw new ApiException(
                    "UPLOAD_VALIDATION_ERROR",
                    $"File too large: exceeds limit of {maxKb} KB.",
                    400,
                    null,
                    new Dictionary<string, object?>
                    {
                        ["expected"] = new Dictionary<string, object?> { ["max_size"] = maxBytes + " bytes" },
                        ["hint"] = "Compress or resize the file, or ask the admin to raise the limit on this endpoint."
                    });
            }
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static readonly HashSet<string> DangerousExtensions = new(StringComparer.Ordinal)
    {
        "php", "php3", "php4", "php5", "php7", "php8", "phtml", "pht", "phps", "phar", "cgi", "pl", "py", "rb", "sh", "bash",
        "asp", "aspx", "jsp", "jspx", "exe", "dll", "bat", "cmd", "com", "msi", "scr", "vbs", "ps1", "js", "mjs", "htm", "html", "xhtml", "htaccess", "htpasswd", "jar"
    };
    private static readonly Dictionary<string, string> MediaExtensions = new(StringComparer.Ordinal)
    {
        ["png"] = "image/png", ["jpg"] = "image/jpeg", ["jpeg"] = "image/jpeg", ["gif"] = "image/gif", ["webp"] = "image/webp", ["pdf"] = "application/pdf"
    };

    /// <summary>File-name rules of the endpoint; returns the last extension (lower case, "" when none).</summary>
    private static string CheckFileName(string filename, UploadEntry entry)
    {
        var allowed = (entry.AllowedExtensions ?? new()).Select(e => e.TrimStart('.').ToLowerInvariant()).ToList();
        var denied = (entry.DeniedExtensions ?? new()).Select(e => e.TrimStart('.').ToLowerInvariant()).ToList();
        var name = filename.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..].ToLowerInvariant();
        var parts = name.Split('.');
        var ext = parts.Length > 1 ? parts[^1] : "";
        if (allowed.Count == 0 && denied.Count == 0) return ext;
        static ApiException Refuse(string msg, string hint) =>
            new("UPLOAD_VALIDATION_ERROR", msg, 400, null, new Dictionary<string, object?> { ["hint"] = hint });
        foreach (var part in parts.Skip(1))
            if (part.Length > 0 && (DangerousExtensions.Contains(part) || denied.Contains(part)))
                throw Refuse($"File type '.{part}' is not allowed (checked in every part of the name).", "Rename the file so that no part of the name is an executable or script extension.");
        if (allowed.Count > 0 && !allowed.Contains(ext))
            throw Refuse(ext.Length == 0 ? "A file without an extension is not allowed." : $"File type '.{ext}' is not allowed.", "Allowed: " + string.Join(", ", allowed) + ".");
        return ext;
    }

    private static string ValidateFile(string filename, string clientContentType, byte[] bytes, UploadEntry entry)
    {
        if (bytes.Length == 0)
            throw new ApiException("UPLOAD_VALIDATION_ERROR", "Uploaded file is empty.", 400);

        var ext = CheckFileName(filename, entry);
        var maxSize = entry.MaxSize;
        if (ext.Length > 0 && entry.MaxSizeByExtension != null && entry.MaxSizeByExtension.TryGetValue(ext, out var perType) && perType > 0)
            maxSize = perType;   // limit per file type overrides the endpoint default

        if (maxSize > 0 && bytes.LongLength > maxSize)
        {
            var sizeKb = (bytes.LongLength + 1023) / 1024;
            var maxKb = (maxSize + 1023) / 1024;
            throw new ApiException(
                "UPLOAD_VALIDATION_ERROR",
                $"File too large: {sizeKb} KB exceeds limit of {maxKb} KB.",
                400,
                null,
                new Dictionary<string, object?>
                {
                    ["expected"] = new Dictionary<string, object?> { ["max_size"] = maxSize + " bytes" },
                    ["hint"] = "Compress or resize the file, or ask the admin to raise the limit on this endpoint."
                });
        }

        // Detect from magic bytes, not the client-supplied Content-Type
        // (trivially spoofable). The detected value is what gets returned.
        var allowed = entry.MimeTypes;
        var restricted = allowed != null && allowed.Count > 0;
        // With an allow-list the type must be PROVEN by the content: falling back to the
        // client-supplied Content-Type would let "text" labelled application/pdf through
        // (the PHP side uses finfo and never trusts the header).
        var sniffed = SniffMimeType(bytes);
        var detected = restricted ? sniffed ?? "application/octet-stream" : DetectMimeType(bytes, clientContentType);

        if (restricted && !allowed!.Contains(detected))
        {
            throw new ApiException(
                "UPLOAD_VALIDATION_ERROR",
                $"Disallowed mime type: '{detected}'.",
                400,
                null,
                new Dictionary<string, object?>
                {
                    ["expected"] = new Dictionary<string, object?> { ["mime_type"] = "one of: " + string.Join(", ", allowed) },
                    ["hint"] = "The mime type is detected from file contents, not the client header — relabeling the client request will not help."
                });
        }

        // With an extension allow-list, a name that claims an image / PDF must be backed by that content (proven by magic bytes).
        if (entry.AllowedExtensions is { Count: > 0 } && entry.MatchExtensionContent && MediaExtensions.TryGetValue(ext, out var expected))
        {
            var content = sniffed ?? "application/octet-stream";
            if (content != expected)
                throw new ApiException(
                    "UPLOAD_VALIDATION_ERROR",
                    $"The content is '{content}' but the name says '.{ext}'.",
                    400,
                    null,
                    new Dictionary<string, object?> { ["hint"] = "The type is detected from the file contents; rename the file to match what it really is." });
        }

        return detected;
    }

    /// <summary>
    /// Stable storage key: 16 random hex chars + an extension derived from the
    /// <b>detected</b> MIME type (SECURITY-REVIEW M6). The client filename never
    /// influences the stored extension, so a mislabeled file (PNG bytes named
    /// "x.html") cannot be stored — and later served — as an executable/renderable
    /// type. Unknown MIME → no extension.
    /// </summary>
    internal static string GenerateKey(string detectedMime)
    {
        var ext = MimeToExtension(detectedMime);
        var bytes = RandomNumberGenerator.GetBytes(8);
        var hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return hex + ext;
    }

    private static string MimeToExtension(string mime) => mime switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/gif" => ".gif",
        "image/webp" => ".webp",
        "application/pdf" => ".pdf",
        "application/zip" => ".zip",
        _ => ""
    };

    private static IStorage BuildStorage(UploadEntry entry)
    {
        var driver = (entry.Storage.Driver ?? "local").ToLowerInvariant();
        return driver switch
        {
            "local" => new LocalStorage(entry.Storage),
            _ => throw new ApiException(
                "UPLOAD_CONFIG_ERROR",
                $"Unsupported storage driver '{driver}'. Only 'local' is supported in v1.",
                500)
        };
    }

    /// <summary>
    /// Magic-byte sniffer covering the common image / PDF / zip families.
    /// Falls back to the client-supplied <c>Content-Type</c> when nothing
    /// matches, finally to <c>application/octet-stream</c>.
    /// </summary>
    internal static string DetectMimeType(byte[] bytes, string clientHint) =>
        SniffMimeType(bytes) ?? (!string.IsNullOrEmpty(clientHint) ? clientHint : "application/octet-stream");

    /// <summary>Magic-byte detection only; <c>null</c> when the content matches no known family.</summary>
    internal static string? SniffMimeType(byte[] bytes)
    {
        if (bytes.Length >= 4)
        {
            // PNG: 89 50 4E 47
            if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                return "image/png";
            // JPEG: FF D8 FF
            if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
                return "image/jpeg";
            // GIF87a / GIF89a
            if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38)
                return "image/gif";
            // PDF: 25 50 44 46
            if (bytes[0] == 0x25 && bytes[1] == 0x50 && bytes[2] == 0x44 && bytes[3] == 0x46)
                return "application/pdf";
            // ZIP / DOCX / XLSX / PPTX: 50 4B 03 04
            if (bytes[0] == 0x50 && bytes[1] == 0x4B && bytes[2] == 0x03 && bytes[3] == 0x04)
                return "application/zip";
        }
        if (bytes.Length >= 12)
        {
            // WebP: RIFF....WEBP
            if (bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
                && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
                return "image/webp";
        }

        return null;
    }
}
