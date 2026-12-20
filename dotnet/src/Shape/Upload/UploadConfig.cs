namespace Shape.Upload;

/// <summary>
/// Per-endpoint upload configuration. Keyed by endpoint name (e.g. <c>"covers"</c>)
/// inside <see cref="Shape.Core.ShapeConfig.Uploads"/>. The wire route is
/// <c>POST /upload/&lt;name&gt;</c>.
/// </summary>
public sealed class UploadEntry
{
    /// <summary>Storage backend configuration.</summary>
    public StorageConfig Storage { get; set; } = new();

    /// <summary>Roles allowed to use this upload endpoint. Empty/null = public.</summary>
    public List<string>? Roles { get; set; }

    /// <summary>Maximum file size in bytes. <c>0</c> = no limit.</summary>
    public long MaxSize { get; set; }

    /// <summary>Allowed mime types (detected from file content, not the client header). Empty/null = any.</summary>
    public List<string>? MimeTypes { get; set; }

    /// <summary>
    /// Allowed file-name extensions (lower case, no dot). Anything else is refused. With this or <see cref="DeniedExtensions"/> set,
    /// executable / server-side / script extensions are refused in EVERY dot-separated part of the name (<c>x.php.jpg</c>), and
    /// for images and PDF the extension must match the detected content.
    /// </summary>
    public List<string>? AllowedExtensions { get; set; }

    /// <summary>With <see cref="AllowedExtensions"/>, an image / PDF name must match the detected content; set <c>false</c> to switch that check off.</summary>
    public bool MatchExtensionContent { get; set; } = true;

    /// <summary>Extensions refused in any position of the name.</summary>
    public List<string>? DeniedExtensions { get; set; }

    /// <summary>MIME types a private attachment may be shown inline with <c>?inline=1</c> (images, PDF; never HTML/SVG). Others stay downloads.</summary>
    public List<string>? InlineMimeTypes { get; set; }

    /// <summary>Size limit per extension (bytes); overrides <see cref="MaxSize"/> for that type.</summary>
    public Dictionary<string, long>? MaxSizeByExtension { get; set; }

    /// <summary>Description shown in manifest output.</summary>
    public string? Description { get; set; }

    /// <summary>
    /// When set, uploads become private attachments: a row of an ordinary table, streamed only through
    /// <c>GET /files/&lt;name&gt;/&lt;id&gt;</c> after the table's roles and row scopes allow it. No public URL is exposed.
    /// </summary>
    public AttachmentsConfig? Attachments { get; set; }
}

/// <summary>
/// Private-attachment settings of an upload endpoint. The table needs the columns
/// <c>id, file_key, filename, mime_type, size_bytes, sha256</c> plus the <see cref="Fields"/>
/// (and any scope/audit columns the app already uses).
/// </summary>
public sealed class AttachmentsConfig
{
    /// <summary>Ordinary table that holds one row per file; needs an <c>Access</c> entry.</summary>
    public string Table { get; set; } = "";

    /// <summary>Multipart form fields copied into the row (e.g. <c>case_id</c>).</summary>
    public List<string> Fields { get; set; } = new();

    /// <summary>Optional: form field → parent table. The caller must be able to read <c>&lt;table&gt;.get(id)</c> before anything is stored.</summary>
    public Dictionary<string, string> Parents { get; set; } = new();

    /// <summary>Optional: map the service's column names (<c>file_key, filename, mime_type, size_bytes, sha256</c>) onto an existing table's columns, e.g. <c>file_key → storage_path</c>; files stored under old keys stay readable.</summary>
    public Dictionary<string, string> Columns { get; set; } = new();

    /// <summary>Optional values for further columns the table requires (value or <c>Func&lt;authContext, parents, object?&gt;</c>), used when the column is not set otherwise.</summary>
    public Dictionary<string, object?> Defaults { get; set; } = new();

    /// <summary>
    /// Optional parent access check for "may attach / delete" being stricter than "may see the parent" (e.g. a project role).
    /// Arguments: action (<c>read</c> download, <c>write</c> upload, <c>delete</c>), the parent rows by form field as the caller sees them,
    /// the auth context, the attachment row for read / delete (null for write). <c>false</c> = refused (403; for <c>read</c> 404, so the file's existence is not revealed).
    /// Runs after the parent was found visible and before anything is stored.
    /// </summary>
    public Func<string, Dictionary<string, Dictionary<string, object?>>, Dictionary<string, object?>, Dictionary<string, object?>?, bool>? Access { get; set; }

    /// <summary>
    /// Called AFTER an attachment was stored (<see cref="OnAttached"/>) or removed (<see cref="OnDeleted"/>) so the app can write its own
    /// history / audit entry. A hook that throws is swallowed and does not undo or fail the operation.
    /// </summary>
    public Action<AttachmentEvent>? OnAttached { get; set; }
    public Action<AttachmentEvent>? OnDeleted { get; set; }
}

/// <summary>Event passed to the attachment hooks: upload name, the attachment (id, filename, mime_type, size, sha256 + declared fields), the parent rows by field and the auth context.</summary>
public sealed record AttachmentEvent(
    string Upload,
    Dictionary<string, object?> Attachment,
    Dictionary<string, Dictionary<string, object?>> Parents,
    Dictionary<string, object?> Auth);

public sealed class StorageConfig
{
    /// <summary>Backend driver name. Currently only <c>"local"</c> is supported in v1.</summary>
    public string Driver { get; set; } = "local";

    /// <summary>Local-disk path (absolute or relative to cwd).</summary>
    public string Path { get; set; } = "";

    /// <summary>Public URL prefix the web server serves files from.</summary>
    public string PublicUrl { get; set; } = "/uploads";
}
