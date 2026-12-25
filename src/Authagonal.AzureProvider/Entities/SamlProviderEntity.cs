using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Authagonal.Core.Models;
using Authagonal.Core.Services;

namespace Authagonal.AzureProvider.Entities;

public sealed class SamlProviderEntity : ITableEntity
{
    public required string PartitionKey { get; set; }
    public required string RowKey { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    public const string ConfigRowKey = "config";

    public required string ConnectionName { get; set; }
    public required string EntityId { get; set; }
    public required string MetadataLocation { get; set; }
    /// <summary>Condensed pasted IdP metadata XML (F49) — set when the IdP has no metadata URL.</summary>
    public string? MetadataXml { get; set; }
    /// <summary>Requested NameIDPolicy format (F51): null = emailAddress default, "none" = omit.</summary>
    public string? NameIdFormat { get; set; }
    /// <summary>SP keypair (base64 PKCS#12), secret-provider-protected (F54). Server-only.</summary>
    public string? SpCertificate { get; set; }
    /// <summary>Force AuthnRequest signing; null = follow IdP metadata WantAuthnRequestsSigned (F54).</summary>
    public bool? SignAuthnRequests { get; set; }

    /// <summary>
    /// Accept IdP-initiated (unsolicited) responses. Rows written before this field existed read false,
    /// which is the safe direction: an existing connection keeps refusing them until an operator opts in.
    /// </summary>
    public bool AllowUnsolicitedResponses { get; set; }
    /// <summary>
    /// <see cref="SamlProviderConfig.OrganizationId"/>. Rows written before this column existed read
    /// null — a tenant-level connection, which is exactly what every one of them is.
    /// </summary>
    public string? OrganizationId { get; set; }
    public required string AllowedDomainsJson { get; set; }
    /// <summary><see cref="SamlProviderConfig.RegistrationDomains"/> as JSON. Null when there are none, and absent on every
    /// row written before the property existed; both read back as an empty list.</summary>
    public string? RegistrationDomainsJson { get; set; }
    public string? IconUrl { get; set; }
    /// <summary>
    /// Mirrors <see cref="SamlProviderConfig.DisableJitProvisioning"/>. Nullable
    /// for back-compat with rows written before this column existed; ToModel()
    /// coerces null → false to preserve the prior behaviour (JIT enabled).
    /// </summary>
    public bool? DisableJitProvisioning { get; set; }
    /// <summary>Negative form of <see cref="SamlProviderConfig.ChallengeMfaAfterLogin"/>: rows lacking
    /// the column read null → false → the local MFA challenge stays on (the safe default).</summary>
    public bool? SkipMfaAfterFederatedLogin { get; set; }
    public string? ProvisioningAttributeParamsJson { get; set; }
    // Rows lacking the column read false → uninvited JIT stays off (the safe default).
    public bool AllowUninvitedJit { get; set; }
    // Rows lacking the column read false → a sign-in that must be fresh needs a stated time (the safe default).
    public bool AllowUnstatedAuthTime { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    public static SamlProviderEntity FromModel(SamlProviderConfig config) => new()
    {
        PartitionKey = config.ConnectionId,
        RowKey = ConfigRowKey,
        ConnectionName = config.ConnectionName,
        EntityId = config.EntityId,
        MetadataLocation = config.MetadataLocation,
        MetadataXml = config.MetadataXml,
        NameIdFormat = config.NameIdFormat,
        SpCertificate = config.SpCertificate,
        SignAuthnRequests = config.SignAuthnRequests,
        AllowUnsolicitedResponses = config.AllowUnsolicitedResponses,
        OrganizationId = config.OrganizationId,
        AllowedDomainsJson = JsonSerializer.Serialize(config.AllowedDomains, AzureJsonContext.Default.ListString),
        RegistrationDomainsJson = config.RegistrationDomains.Count > 0
            ? JsonSerializer.Serialize(config.RegistrationDomains, AzureJsonContext.Default.ListString)
            : null,
        IconUrl = config.IconUrl,
        DisableJitProvisioning = config.DisableJitProvisioning,
        SkipMfaAfterFederatedLogin = config.SkipMfaAfterFederatedLogin,
        ProvisioningAttributeParamsJson = config.ProvisioningAttributeParams.Count > 0
            ? JsonSerializer.Serialize(config.ProvisioningAttributeParams, AzureJsonContext.Default.ListString)
            : null,
        AllowUninvitedJit = config.AllowUninvitedJit,
        AllowUnstatedAuthTime = config.AllowUnstatedAuthTime,
        CreatedAt = config.CreatedAt,
        UpdatedAt = config.UpdatedAt,
    };

    /// <remarks>
    /// Takes the partitioner because <c>PartitionKey</c> carries the <c>{env}|</c> prefix outside the live
    /// env, and this field is the model's IDENTITY — it is echoed to callers and fed straight back into
    /// <c>PK()</c> on the next write. Unstripped, a read-modify-write re-prefixes it and targets a phantom
    /// row: the update returns 200 and changes nothing. Stripping was done at two of the nine stores that
    /// needed it, so it is a required parameter here rather than a call-site convention.
    /// </remarks>
    public SamlProviderConfig ToModel(EnvPartitioner partitioner) => new()
    {
        ConnectionId = partitioner.Strip(PartitionKey),
        ConnectionName = ConnectionName,
        EntityId = EntityId,
        MetadataLocation = MetadataLocation,
        MetadataXml = MetadataXml,
        NameIdFormat = NameIdFormat,
        SpCertificate = SpCertificate,
        SignAuthnRequests = SignAuthnRequests,
        AllowUnsolicitedResponses = AllowUnsolicitedResponses,
        OrganizationId = OrganizationId,
        AllowedDomains = JsonSerializer.Deserialize(AllowedDomainsJson, AzureJsonContext.Default.ListString) ?? [],
        RegistrationDomains = string.IsNullOrEmpty(RegistrationDomainsJson)
            ? []
            : JsonSerializer.Deserialize(RegistrationDomainsJson, AzureJsonContext.Default.ListString) ?? [],
        IconUrl = IconUrl,
        DisableJitProvisioning = DisableJitProvisioning ?? false,
        SkipMfaAfterFederatedLogin = SkipMfaAfterFederatedLogin ?? false,
        ProvisioningAttributeParams = string.IsNullOrEmpty(ProvisioningAttributeParamsJson)
            ? []
            : JsonSerializer.Deserialize(ProvisioningAttributeParamsJson, AzureJsonContext.Default.ListString) ?? [],
        AllowUninvitedJit = AllowUninvitedJit,
        AllowUnstatedAuthTime = AllowUnstatedAuthTime,
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
    };
}
