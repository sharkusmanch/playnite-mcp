# How to reach the server from other machines

By default only programs on this PC can connect. This guide opens the server to one network, such as a Tailscale tailnet, while keeping it working locally.

You need administrator rights once, for the Windows setup.

## 1. Find the address

Use an IPv4 address of this PC on the network you want, for example its Tailscale address:

```powershell
tailscale ip -4
```

## 2. Add it to the listen addresses

In the settings, set **Listen addresses** to `127.0.0.1` plus the address, separated by a comma:

```
127.0.0.1, 100.64.0.1
```

`127.0.0.1` is always included even if you leave it out. To listen on every network interface, including your LAN, use `*` instead.

When an address is added, the **Access** tab shows the Windows commands for it, with **Copy** buttons. Click **Save**.

## 3. Reserve the URLs and open the firewall

In an **administrator** terminal, run the commands from the **Access** tab. For a Tailscale address they look like this:

```powershell
netsh http add urlacl url=http://127.0.0.1:39821/ user="DOMAIN\you"
netsh http add urlacl url=http://100.64.0.1:39821/ user="DOMAIN\you"
New-NetFirewallRule -DisplayName "Playnite MCP Server" -Direction Inbound -Protocol TCP -LocalPort 39821 -Action Allow -RemoteAddress 100.64.0.0/10
```

Both reservations are needed: once the port has any reservation, `127.0.0.1` needs one too. With `*`, a single reservation for `http://+:39821/` covers everything.

## 4. Restart Playnite

The status line should now read like:

```
Running at http://127.0.0.1:39821/mcp. Reachable from other machines at http://100.64.0.1:39821/mcp.
```

## 5. Connect from the other machine

Use `http://100.64.0.1:39821/mcp` with the **read-only token**. The full-access token is refused from other machines unless you tick **Allow full access from other machines**.

Plain HTTP sends the token unencrypted, so prefer an encrypted network such as Tailscale.

## If the address changes

If Tailscale isn't connected yet when Playnite starts, the server runs on `127.0.0.1` and tries the address again every minute. If the address changes for good (for example after a headscale renumber), update **Listen addresses**, add a reservation for the new address, and restart Playnite.

## See also

- [Listening on the network](../explanation/listening-on-the-network.md): why Windows needs the reservations
- [Troubleshoot](troubleshoot.md)
