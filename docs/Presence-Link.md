# Presence Link

Presence 1.12.0 can run one scanner and one private shared profile across two Windows PCs. The host keeps its database on its own disk. A follower shows the host's devices, activity, and timeline and can edit device labels, assignments, categories, tracking, and saved network names. Scanning, notifications, and settings are controlled on the host. No SQLite file is opened over the network. Standalone installs are unchanged until configured.

## Configure

1. Update both PCs and back up each existing profile. The host continues to use its existing profile. The follower's old standalone data stays on disk but is not imported or used while following.
2. Allocate a private Tailscale IPv4 address on the host. Create or obtain a TLS certificate with that address in its IP subject alternative name. Keep the PKCS#12 file and pairing configuration in a directory accessible only to the expected Windows account. Generate a unique random 32-byte key and format it as 64 hexadecimal characters.
3. Create `%LOCALAPPDATA%\Presence\presence-link.json` for the operator on each PC, using the fields below. Replace placeholders; never upload a pairing file or certificate key. Restrict the endpoint to the intended tailnet peer in your network policy; optionally set the host's `PeerAddress` to enforce the follower's Tailscale IPv4 at the app too. Do not publish the service, use Funnel, forward a router port, or bind it to a LAN/WAN address.
4. Quit Presence on each PC and start it again. Host and follower can start quietly at Windows sign-in. If the host is asleep, signed out, or offline, the follower labels its last data stale and reconnects automatically when the host returns. Only the host scans, so an offline host does not record new activity.

| Profile | JSON fields |
| --- | --- |
| Host | `Role: "host"`, `Token`, `BindAddress`, `Port: 18769`, absolute `CertificatePath`, `CertificatePassword`, optional `PeerAddress` |
| Follower | `Role: "client"`, same `Token`, `Url` (HTTPS origin with trailing slash), optional `CertificatePin` (SHA-256 hex of the exact certificate; required for a self-signed host) |

A locally trusted certificate can use normal Windows trust without a pin. Self-signed pinning requires the exact fingerprint, valid certificate dates, and a matching origin name. When renewing, replace the pin on the follower securely. The executable's `--link-check path.json` option checks the active follower configuration and writes status and counts, not identifiers or secrets. To revert to standalone, quit Presence and move the pairing configuration aside. Existing local data on the follower becomes available again. Do not use both modes against the same database.

Current limits: no offline editing or automatic merge of independent pre-existing histories; historical views on the follower contain the most recent 12,000 events. The host's database retains its configured history.
