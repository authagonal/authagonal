using System.Text.Json.Serialization;
using Authagonal.Core.Models;

namespace Authagonal.AzureProvider;

[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(ScimGroupUnconfirmed))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(List<OrganizationDomain>))]
[JsonSerializable(typeof(OrganizationSignInRules))]
[JsonSerializable(typeof(OrganizationScimSettings))]
[JsonSerializable(typeof(OrganizationMembershipScim))]
internal partial class AzureJsonContext : JsonSerializerContext
{
}
