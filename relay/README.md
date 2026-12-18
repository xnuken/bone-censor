# BoneCensor relay

The server behind **live control**: players' control codes go through it
instead of being pasted, so they arrive by themselves within a few
seconds. It's a set of mailboxes, each holding only the latest message.

Like the rest of BoneCensor, the relay and this README were written by AI
(Anthropic's Claude), and no person has reviewed or audited the code or its
cryptography. See [AI usage](../README.md#ai-usage) before relying on it.

BoneCensor doesn't run a public relay. Whoever wants live control runs their
own, usually the controller, and gives its address to the people they
control. Each relay only serves the people who know its address.

What it can see is limited by design:

- Each player controlled has a pairing secret of their own, in the pairing
  key the controller made for them. The keys below are derived from it.
- A mailbox's id is a hash of the key that writes to it, so it isn't linked
  to either player or to the controller's own key. The relay only stores
  writes signed with that key, and each write must be newer than the last.
  The key that writes a player's codes comes from the controller's own key
  and the secret together, so only the controller can write there, even if
  someone else sees the pairing key. Receipts go back through a mailbox
  whose key comes from the secret alone.
- Messages are encrypted (ChaCha20-Poly1305) with another key from the
  secret. The relay can't read them; inside is an ordinary signed control
  code that the plugin checks the same way as a pasted one.
- Messages are deleted after 7 days. Nothing else is stored. It keeps at
  most 10,000 mailboxes (`MAX_MAILBOXES`), so nobody can fill its disk, and
  one address (an IPv4 address, or an IPv6 /64) can make at most 200 new
  ones a week (`MAX_BOXES_PER_ADDRESS`), so nobody can fill it alone and
  lock others out. That count is kept in memory only, under a keyed hash of
  the address, and forgotten after a week or a restart.

Like any server, it does see the IP addresses that connect to it.

The protocol is described at the top of [src/relay.rs](src/relay.rs). It's a
small Rust server; `cargo test` runs its tests.

## Running it

With Docker:

```sh
cd relay
docker compose up -d --build
```

It listens on port 8080 and keeps mailboxes in the `relay-data` volume.
Each mailbox is at most about 350 KB, so the default 10,000 mailboxes need
at most about 3.5 GB of disk; set `MAX_MAILBOXES` lower on a small server.
The image is just the relay, a few megabytes.

Without Docker, build it with [Rust](https://rustup.rs) and run the binary
it makes, which needs nothing else installed:

```sh
cargo build --release
PORT=8080 DATA_DIR=./data ./target/release/bonecensor-relay
```

Put it behind a reverse proxy that does TLS, and set `TRUST_PROXY` so its
limits (60 requests a minute per address, `RATE_LIMIT`, and the new
mailboxes above) see players' addresses rather than the proxy's. It then
takes the **last** `X-Forwarded-For` entry, the one your proxy added;
anything before it was sent by the client and could be made up. Don't put a
second proxy in front that adds its own entry.

- Proxy on another machine: set `TRUST_PROXY` to its address (several,
  separated by commas, if there's more than one). The header is then only
  believed from there.
- Proxy on the same machine, without Docker: set `BIND=127.0.0.1` so only
  this machine can reach the relay, and `TRUST_PROXY=127.0.0.1`.
- Proxy on the same machine, with Docker: requests reach the relay from
  Docker's network, so change `ports` to `"127.0.0.1:8080:8080"` and set
  `TRUST_PROXY: "1"`, which believes the header from anyone who can reach the
  port. Only use `"1"` when nothing but the proxy can; the relay warns about
  it when it starts.

`BIND` is the address the relay listens on, `0.0.0.0` (everywhere) by
default. With
[Caddy](https://caddyserver.com), for example:

```
relay.example.com {
    reverse_proxy localhost:8080
}
```

Then put its address, like `https://relay.example.com`, in the plugin's
**Control > Live control > Relay**, and give it to the people you control
to put in theirs.

This is live control v2. Plugins from before it, and relays from before it,
don't work with the other: update both, and everyone pairs again with a new
key from their controller.

A player checking every 5 seconds (the plugin's default) makes 720 requests
an hour while logged in. Each is a small file read, so even the smallest VPS
serves a large group.

## Updating by itself

The relay can keep itself up to date: a timer on its server checks this
repository every 15 minutes and, when there's a new release that changed
the relay, rebuilds and restarts it. The server only pulls the public
repository, so nothing logs in to it and Forgejo holds no keys for it.

It follows releases (`build-*` tags), not every commit, so the relay
changes when the plugin players get does; the two have to speak the same
protocol. Releases are only tagged once the build and tests pass.

On the server, run the relay from a clone of the repository, with Docker
Compose and as a user who can run `docker`:

```sh
git clone https://git.ishgard.net/julie/bone-censor.git
cd bone-censor
relay/deploy/update.sh --build      # start it at the latest release
sudo relay/deploy/install.sh        # check for updates every 15 minutes
```

Put your own settings in `relay/docker-compose.override.yml` rather than
editing `docker-compose.yml`, which the update would refuse to overwrite.
Docker Compose reads it by itself. Behind a proxy on the same machine:

```yaml
services:
  relay:
    ports: !override
      - "127.0.0.1:8080:8080"
    environment:
      TRUST_PROXY: "1"
```

`journalctl -u bonecensor-relay-update` shows what each check did, and
`relay/deploy/update.sh` updates at once.

### Without Docker

For a relay run by systemd straight from the binary, as
`bonecensor-relay.service` running `/usr/local/bin/bonecensor-relay`,
`relay/deploy/systemd/` does the same without git or Docker, the way
wowf-watch's VM keeps itself current:

- A timer runs `bonecensor-relay-update` every 15 minutes as its own user,
  `relay-update` (not the relay's: the relay faces the internet, and root
  trusts what this user builds). When a new release changed the relay, it
  downloads it, runs its tests and builds it in `/data/relay-update`.
- Then, as root, `bonecensor-relay-update install` installs the new relay,
  restarts it, and puts the old one back if it doesn't answer within 10
  seconds. That step runs after every run, whether or not it succeeded, and
  also refreshes the script and its unit and timer from the release, so
  changes to them need no hand-copying.
- systemd runs the script from its copy in `/opt/bonecensor-relay/bin`, as
  SELinux won't let it run programs from `/data`.

It needs Rust (`cargo`), `curl`, `jq` and `python3`, and the server must be
able to reach the repository. Once, from a copy of that folder on the
server:

```sh
sudo sh install.sh
journalctl -fu bonecensor-relay-update     # what was built, and failures
```

## Checking it

`GET /v2/health` says what the relay is and how it's doing:

```sh
curl https://your-relay.example/v2/health
{"build":"build-1ee64d6","full":false,"protocol":2,"service":"bonecensor-relay","storage":"ok","uptime":5025,"version":"0.1.0"}
```

`build` is the release it was built from (null when built by hand without
`RELAY_BUILD` set), `uptime` is in seconds, `storage` turns to `"failing"`
(with status 503) when it can't save messages, and `full` means it's
holding `MAX_MAILBOXES` and refuses new pairings until old ones expire.
BoneCensor's Control tab shows this under Live control, and says when the
relay's protocol doesn't match its own. The updates above use it to tell
whether a new relay came up.

## Testing the plugin against a relay

With a relay running locally, the plugin's tests include one that sends and
fetches codes through it:

```sh
BONECENSOR_RELAY=http://localhost:8080 dotnet test
```
