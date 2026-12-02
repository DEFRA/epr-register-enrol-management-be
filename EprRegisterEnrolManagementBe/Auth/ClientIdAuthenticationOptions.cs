using Microsoft.AspNetCore.Authentication;

namespace EprRegisterEnrolManagementBe.Auth;

public class ClientIdAuthenticationOptions : AuthenticationSchemeOptions
{
    /// <summary>
    /// Name of the request header carrying the client ID.
    /// </summary>
    public string HeaderName { get; set; } = ClientIdDefaults.DefaultHeaderName;

    /// <summary>Optional header carrying the end user's identifier.</summary>
    public string UserIdHeaderName { get; set; } = ClientIdDefaults.DefaultUserIdHeaderName;

    /// <summary>Optional header carrying the end user's display name.</summary>
    public string UserNameHeaderName { get; set; } = ClientIdDefaults.DefaultUserNameHeaderName;

    /// <summary>Optional header carrying the caller's role. See <see cref="ClientIdDefaults.DefaultRoleHeaderName"/>.</summary>
    public string RoleHeaderName { get; set; } = ClientIdDefaults.DefaultRoleHeaderName;

    /// <summary>Optional header carrying the caller's nation scope. See <see cref="ClientIdDefaults.DefaultNationHeaderName"/>.</summary>
    public string NationHeaderName { get; set; } = ClientIdDefaults.DefaultNationHeaderName;

    /// <summary>
    /// Name of the request header carrying the BFF-computed HMAC signature
    /// over the trust headers. Used to prove the headers originated from a
    /// caller that holds the secret registered for its clientId in
    /// <see cref="ClientSecrets"/>; defends
    /// against direct backend access bypassing the BFF.
    /// </summary>
    public string SignatureHeaderName { get; set; } = ClientIdDefaults.DefaultSignatureHeaderName;

    /// <summary>
    /// Header carrying the BFF's ISO-8601 UTC instant for the request. Part
    /// of the v3 canonical signing payload — bounds replay windows.
    /// </summary>
    public string TimestampHeaderName { get; set; } = ClientIdDefaults.DefaultTimestampHeaderName;

    /// <summary>
    /// Header carrying a per-request opaque nonce minted by the BFF (e.g.
    /// base64url of 16 random bytes). Part of the v3 canonical signing
    /// payload — single-use within the replay cache TTL.
    /// </summary>
    public string NonceHeaderName { get; set; } = ClientIdDefaults.DefaultNonceHeaderName;

    /// <summary>
    /// Per-caller secrets used to validate the <see cref="SignatureHeaderName"/>
    /// HMAC, keyed by the <c>clientId</c> each caller is expected to assert.
    /// Signature verification looks up the secret registered for the
    /// clientId in the request and verifies against that specific secret —
    /// an unrecognized clientId is rejected exactly like a bad signature.
    /// When non-empty, every authenticated request MUST present a valid
    /// signature or the handler fails closed. When empty the handler falls
    /// back to header-trust mode (development/local only). See RA-345 and
    /// ADR-0005's "Follow-up: per-caller shared secrets" section — this
    /// replaces the single <c>AUTH_SHARED_SECRET</c> that both callers
    /// (management-fe and epr-register-enrol-backend) previously shared.
    /// </summary>
    public IReadOnlyDictionary<string, string> ClientSecrets { get; set; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// RA-751: the clientIds of read-only callers (the Admin UI). A request
    /// asserting one of these is authenticated exactly like any other caller
    /// (same signature, timestamp and nonce rules) and then carries the
    /// <see cref="CallerAccessPolicies.AccessClaimType"/> claim with value
    /// <see cref="CallerAccessPolicies.ReadOnlyAccess"/>, which the
    /// authorization policies in <see cref="CallerAccessPolicies"/> use to
    /// keep the caller to GET/HEAD on the routes that opt in. Membership does
    /// not depend on a secret being configured, so a read-only caller stays
    /// read-only in Development header-trust mode too. See ADR-0010.
    /// </summary>
    public IReadOnlySet<string> ReadOnlyClientIds { get; set; } =
        new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// RA-600: the clientIds that may call routes under
    /// <see cref="CallerAccessPolicies.OperatorBackendOnly"/>: the operator backend
    /// and, where test organisations are enabled (never prod), the mgmt-tests
    /// journey suite, which stands in for the backend (ADR-0009).
    /// </summary>
    public IReadOnlySet<string> OperatorBackendClientIds { get; set; } =
        new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Maximum permitted absolute difference between the BFF-supplied
    /// timestamp header and the backend's clock. Enforced in both
    /// directions to bound replay windows even if a request is captured
    /// before the BFF clock advances. Defaults to 5 minutes.
    /// </summary>
    public TimeSpan MaxClockSkew { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Lifetime of a consumed nonce in the Mongo-backed replay store
    /// (<see cref="IClientIdAuthNonceStore"/>), enforced via a TTL index on
    /// the stored document's expiry. Should be at least
    /// <c>2 * MaxClockSkew</c> so a request that arrived at the edge of the
    /// freshness window cannot be replayed by re-using a nonce that has
    /// already aged out of the store. Defaults to 10 minutes.
    /// </summary>
    public TimeSpan ReplayCacheTtl { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Maximum permitted length (in UTF-16 chars) of the client id
    /// header. Oversize values are rejected with 401 BEFORE any further
    /// processing — avoids attacker-controlled header bytes feeding into
    /// downstream allocations or HMAC computation.
    /// </summary>
    public int MaxClientIdLength { get; set; } = 256;

    /// <summary>
    /// Maximum permitted length of the user id header. Persisted into
    /// <c>WorkItem.AuditLog.CreatedBy</c> and <c>WorkItemNote.CreatedBy</c>
    /// — capping defends Mongo document size against a misbehaving BFF or
    /// a caller that holds the shared secret.
    /// </summary>
    public int MaxUserIdLength { get; set; } = 128;

    /// <summary>
    /// Maximum permitted length of the user display name header. Persisted
    /// into <c>WorkItem.AuditLog.CreatedByName</c> and
    /// <c>WorkItemNote.CreatedByName</c>.
    /// </summary>
    /// <remarks>
    /// The cap is on the header as sent, which may be percent-encoded: the
    /// Admin UI (RA-751) sends <c>encodeURIComponent(name)</c>. An Entra
    /// display name is at most 256 characters, and encoding turns one UTF-16
    /// character into at most 9 ASCII ones (a BMP character above U+07FF is 3
    /// UTF-8 bytes, each <c>%XX</c>; a surrogate pair is 4 bytes, 12 chars for
    /// 2), so the longest valid name arrives as 256 × 9 = 2304 chars. A lower
    /// cap would 401 a support user with a long non-ASCII name on every call.
    /// One cap for every caller, not a larger one for the Admin UI only: this
    /// check runs before the signature is verified, so the client id it could
    /// key on is still unproven and any caller could claim the Admin UI's.
    /// </remarks>
    public int MaxUserNameLength { get; set; } = MaxEntraDisplayNameLength * MaxPercentEncodedCharsPerChar;

    /// <summary>Entra ID's limit on a user's <c>displayName</c>.</summary>
    internal const int MaxEntraDisplayNameLength = 256;

    /// <summary>
    /// The most ASCII characters <c>encodeURIComponent</c> emits per UTF-16
    /// character: three <c>%XX</c> triplets for a 3-byte UTF-8 BMP character.
    /// </summary>
    internal const int MaxPercentEncodedCharsPerChar = 9;

    /// <summary>
    /// Maximum permitted length of the role header. Persisted into the
    /// <c>user:role</c> claim.
    /// </summary>
    public int MaxUserRoleLength { get; set; } = 64;

    /// <summary>
    /// Maximum permitted length of the nation header. Persisted into the
    /// <c>user:nation</c> claim.
    /// </summary>
    public int MaxUserNationLength { get; set; } = 32;

    /// <summary>
    /// Maximum permitted length of the HMAC signature header. Base64 of
    /// SHA-256 is 44 chars; the default leaves headroom for any future
    /// algorithm bump while preventing megabyte-sized signatures from
    /// reaching the constant-time comparator.
    /// </summary>
    public int MaxSignatureLength { get; set; } = 256;

    /// <summary>
    /// Maximum permitted length of the timestamp header. ISO-8601 with
    /// offset is well under 40 chars.
    /// </summary>
    public int MaxTimestampLength { get; set; } = 64;

    /// <summary>
    /// Maximum permitted length of the nonce header.
    /// </summary>
    public int MaxNonceLength { get; set; } = 128;
}
