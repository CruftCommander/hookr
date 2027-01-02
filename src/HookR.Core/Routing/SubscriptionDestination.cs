using System.Text.Json;
using System.Text.Json.Serialization;

namespace HookR.Core.Routing;

/// <summary>
/// Where a subscription's events go: a kind and that kind's own settings (ADR 0008, decision 4). Core never reads the
/// settings; only the <see cref="Delivery.IDestinationSink"/> and <see cref="Delivery.IDestinationValidator"/> of the
/// same kind do. The settings never hold a secret, and they are never logged, because a URL's query can carry a token.
/// </summary>
/// <param name="Kind">
/// The sink kind, for example <c>http</c>, matched by exact case. It is text and not an enum, so a new kind changes no
/// type here.
/// </param>
/// <param name="Settings">
/// The kind's settings, a JSON object. Pass an element that owns its data (<see cref="JsonElement.Clone"/>), because one
/// read from a <see cref="JsonDocument"/> stops working when the document is disposed.
/// </param>
/// <param name="Key">
/// What identifies the destination, from <see cref="Delivery.IDestinationValidator.KeyFor"/> (card P-16). Subscriptions
/// with one key share a circuit and a concurrency cap. Null when nothing filled it in: the subscription then has its own.
/// It is here and not beside the destination, so a changed destination never keeps the old one's key. It is never written
/// to JSON, because it can hold the path of a URL, which the admin API masks.
/// </param>
public sealed record SubscriptionDestination(string Kind, JsonElement Settings, [property: JsonIgnore] string? Key = null);
