# 9. Destination address check

## Context

A subscription names a URL, and HookR connects to it from inside the deployment's network. Without a check, anyone who can save a subscription can make HookR send requests to places they can't reach themselves: HookR's own database, an internal admin page, or the metadata service that hands out cloud credentials. This is server-side request forgery (SSRF).

Blocking private addresses outright isn't enough, because internal services usually sit on private addresses. They are the normal destination for HookR, not the exception.

The portfolio plan settles the rule: private addresses are blocked unless the deployment's configuration lists the exact host and port. This record says how the rule works. It adds to [ADR 0008](0008-subscriptions-routing-and-destinations.md), which covers what a destination is.

## Decision

### 1. The check runs on the connection

The HTTP sink sets `SocketsHttpHandler.ConnectCallback`. For each new connection, it does this:

1. Looks up the host name once.
2. Checks every address in the answer.
3. Connects to those same addresses, never to the name.

There is no second lookup, so a DNS answer that changes after the check changes nothing. If any address in the answer is blocked, nothing is sent and the attempt fails with `blocked_address`. It's retried like any other failure, because DNS or the list can be corrected.

Nothing may go around the hook, so the sink follows no redirect, uses no proxy, and speaks HTTP/1.1 only. HTTP/3 doesn't use the hook.

An idle connection stays open and is used again for the same host and port. It was checked when it opened.

### 2. What is blocked

| Verdict | Addresses |
| --- | --- |
| Never reached, listed or not | Link-local (`169.254.0.0/16`, `fe80::/10`), which holds the clouds' metadata services; AWS's IPv6 metadata address (`fd00:ec2::254`); unspecified (`0.0.0.0`, `::`); multicast; broadcast |
| Reached only when listed | Loopback; private; carrier-grade NAT; `fc00::/7`; NAT64; 6to4; every other range in IANA's two special-purpose registries; every IPv6 address outside `2000::/3` |
| Reached | Every other address |

An IPv4 address can travel inside an IPv6 one. An IPv4-mapped address (`::ffff:10.0.0.5`) is treated as the IPv4 address itself. For NAT64, 6to4, Teredo, IPv4-compatible, and IPv4-translated addresses, both forms are checked, and both must pass.

### 3. The list

| Setting | Meaning |
| --- | --- |
| `HookR:Http:AllowedDestinations` | Exact host and port pairs, such as `orders.internal:8443` or `[fd12::10]:8443`. Empty by default. |
| `HookR:Http:AllowedNetworks` | Ranges in CIDR form, such as `10.20.0.0/16`. A range allows every port. Empty by default. |
| `HookR:Http:AllowNetworkRanges` | Must be `true` for any range to be accepted. `false` by default. |

The list is part of the deployment's configuration. No route reads or changes it, so an admin token can't widen what HookR reaches. A pair is compared with the host and port in the URL, not with what the name resolves to. Listing a name doesn't list its address under another name.

Startup fails when an entry is malformed, covers an address that is never reached, or leads to HookR's own database. The Host passes in the database's host and port, so the sink never sees the connection string. A range covers the database if it holds any of its addresses, whatever the port.

### 4. Saving a subscription

The `http` kind's validator applies the same check when a subscription is saved. It's an early error for the person saving it. The check on the connection is the one that protects.

Neither error says which address the name resolved to, because the answer would let a caller map the network.

### Rejected

- **Checking only when the subscription is saved.** A DNS answer can change a minute later.
- **Checking the name, then letting `HttpClient` connect.** It would look the name up again, and the second answer could differ.
- **Skipping the blocked addresses and using the rest.** A name with both public and private addresses is either a mistake or an attack. Failing shows it.
- **A list that the admin API can change.** One stolen admin token would then reach the whole network.
- **Plain HTTP for listed destinations.** HTTPS also proves that the server is the one the name belongs to.

## Status

Accepted.

## Consequences

- **Every internal destination needs an entry, and a restart.** The error `blocked_address` on a delivery means that the entry is missing or the name resolves somewhere unexpected.
- **Azure's platform address `168.63.129.16` isn't blocked.** It's a public address that Azure answers inside its own networks, so no registry lists it. HookR's queue destinations are on AWS, so that is where it's expected to run. A deployment on Azure should block it in the network.
- **The check knows the address, not what is behind it.** A public address that forwards to a private service passes. So does another name for the database that appears after startup, if it's listed.
- **A Host that reaches its database through a local socket can't list anything.** The socket has no address to compare, and the same database may also answer on a port. Connect by host name instead.
- **The database is compared at startup only.** If its address changes later, a listed range may cover it until the next restart.
- **Startup needs DNS when something is listed on the database's port, or as a range.** If the database's name can't be looked up then, startup fails.
- **A range is a wide door.** It allows every port of every address in it, for anyone who can save a subscription. Prefer pairs.
- **A proxy for outbound traffic isn't supported.** HookR would connect to the proxy, and the proxy would do the lookup.
- **IANA's registries change.** A new special-purpose range is reached until the list in `DestinationAddressPolicy` has it.
