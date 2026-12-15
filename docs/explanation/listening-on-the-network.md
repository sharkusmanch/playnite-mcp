# Listening on the network

The server uses Windows' built-in HTTP server (HTTP.sys, through .NET's `HttpListener`). That choice shapes how opening it to other machines works.

## Why `127.0.0.1` and not `localhost`

A `localhost` prefix makes HTTP.sys listen on every address of the PC and route by the `Host` header. A request to the PC's LAN address with `Host: localhost` would then reach the server. A `127.0.0.1` prefix binds that address only, so the server uses it, and treats `localhost` in the setting as `127.0.0.1`.

## Why Windows asks for reservations

Windows lets a program that isn't running as administrator register `http://127.0.0.1:<port>/`, and nothing else, unless an administrator has reserved the URL for that user (`netsh http add urlacl`). Playnite doesn't run as administrator, so each extra address needs a one-time reservation.

Two rules make this less obvious than it sounds:
- **Reservations are per kind of host.** HTTP.sys treats a wildcard (`http://+:39821/`) and an IP address (`http://100.64.0.1:39821/`) as separate namespaces, so a wildcard reservation doesn't cover an IP address.
- **Once a port has any reservation, every address on it needs one, `127.0.0.1` included.** Without it, `127.0.0.1` is refused (access denied). And if `127.0.0.1` was registered before the reservation existed, the added address reports a conflict with an existing registration, although no other program has it. This was found on a real setup and reproduced on a spare port, which is why the settings list a `127.0.0.1` reservation first.

With `*`, the server registers only the wildcard, which serves `127.0.0.1` too, so one reservation suffices.

## Why `127.0.0.1` is always included

Agents on the PC itself shouldn't depend on a VPN. A Tailscale address may not exist yet when Playnite starts at logon, and can change. So the server listens on `127.0.0.1` first, and:
- an added address that fails doesn't stop the server; it's retried every minute;
- the status line and a notification say which address isn't listening and why, and the notification clears once it is;
- only a `127.0.0.1` failure (for example, the port is taken) stops the server, because then nothing works.

## Why remote clients get read tools only by default

The server speaks plain HTTP. On a LAN, a token can be read by anyone who can see the traffic; on Tailscale it's encrypted by the tunnel. Rather than assume which, the server refuses the full-access token from any address that isn't this PC's own, unless you opt in. Reading the library from another machine is the common case and the low-risk one.

## The firewall rule

The suggested rule only admits the tailnet (`100.64.0.0/10`) when every added address is a Tailscale address, and otherwise only private networks. Windows Firewall applies it to the port, so it also limits a `*` listener.

## Sources

- [UrlPrefix Strings](https://learn.microsoft.com/en-us/windows/win32/http/urlprefix-strings) (Microsoft Learn): host categories, and why IP-bound prefixes are not a security boundary on their own
- [Namespace Reservations, Registrations, and Routing](https://learn.microsoft.com/en-us/windows/win32/http/namespace-reservations-registrations-and-routing) (Microsoft Learn)
