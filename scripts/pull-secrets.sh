#!/bin/sh
# Writes the Eloverblik and Telegram tokens, the Sensibo API key and the Shelly Cloud key from Key Vault into
# deploy/local/.env (mode 600). The Sensibo and Shelly keys are optional: without the secret, .env keeps whatever
# Sensibo__ApiKey, Shelly__AuthKey or Shelly__Properties__hjem__AuthKey (Hjem's own key) it has.
#
# For the Linux machine. Requires `az login` (`az login --use-device-code` without a browser) with read
# access to the vault's secrets. An existing .env keeps its other settings; otherwise it is created from
# .env.example. The tokens are passed through a pipe, never on a command line or in the environment.
#
#   scripts/pull-secrets.sh [path/to/.env]      # KEY_VAULT=<name> overrides the vault
#
# Restart afterwards: cd deploy/local && docker compose up -d
set -eu

vault=${KEY_VAULT:-kv-em-dev-skljlmd6ey75m}
local_dir=$(cd "$(dirname "$0")/../deploy/local" && pwd)
target=${1:-$local_dir/.env}

get() {
  value=$(az keyvault secret show --vault-name "$vault" --name "$1" --query value -o tsv) || value=
  value=$(printf '%s' "$value" | tr -d '\r\n')
  if [ -z "$value" ]; then
    echo "Could not read '$1' from Key Vault '$vault'. Run 'az login' with an account that can read its secrets." >&2
    exit 1
  fi
  printf '%s' "$value"
}

ELOVERBLIK_TOKEN=$(get Eloverblik--RefreshToken)
TELEGRAM_TOKEN=$(get Telegram--BotToken)
SENSIBO_KEY=$(az keyvault secret show --vault-name "$vault" --name Sensibo--ApiKey --query value -o tsv 2>/dev/null | tr -d '\r\n') || SENSIBO_KEY=
SHELLY_KEY=$(az keyvault secret show --vault-name "$vault" --name Shelly--AuthKey --query value -o tsv 2>/dev/null | tr -d '\r\n') || SHELLY_KEY=
SHELLY_HJEM_KEY=$(az keyvault secret show --vault-name "$vault" --name Shelly--Properties--hjem--AuthKey --query value -o tsv 2>/dev/null | tr -d '\r\n') || SHELLY_HJEM_KEY=

if [ -f "$target" ]; then source=$target; else source=$local_dir/.env.example; fi

umask 077
tmp=$(mktemp "$(dirname "$target")/.env.XXXXXX")
trap 'rm -f "$tmp"' EXIT

# The first input is the values, one a line in this order; printf is part of the shell, so they are in no process list.
printf '%s\n' "$ELOVERBLIK_TOKEN" "$TELEGRAM_TOKEN" "$SENSIBO_KEY" "$SHELLY_KEY" "$SHELLY_HJEM_KEY" | awk '
  NR == FNR { value[FNR] = $0; if (FNR == 5) { s = value[3] == ""; h = value[4] == ""; j = value[5] == "" } next }
  /^Eloverblik__RefreshToken=/ { print "Eloverblik__RefreshToken=" value[1]; e = 1; next }
  /^Telegram__BotToken=/       { print "Telegram__BotToken=" value[2]; t = 1; next }
  /^Sensibo__ApiKey=/ && value[3] != "" { print "Sensibo__ApiKey=" value[3]; s = 1; next }
  /^Shelly__AuthKey=/ && value[4] != ""  { print "Shelly__AuthKey=" value[4]; h = 1; next }
  /^Shelly__Properties__hjem__AuthKey=/ && value[5] != "" { print "Shelly__Properties__hjem__AuthKey=" value[5]; j = 1; next }
  { print }
  END {
    if (!e) print "Eloverblik__RefreshToken=" value[1]
    if (!t) print "Telegram__BotToken=" value[2]
    if (!s) print "Sensibo__ApiKey=" value[3]
    if (!h) print "Shelly__AuthKey=" value[4]
    if (!j) print "Shelly__Properties__hjem__AuthKey=" value[5]
  }
' - "$source" > "$tmp"

chmod 600 "$tmp"
mv "$tmp" "$target"
trap - EXIT
written="Eloverblik__RefreshToken, Telegram__BotToken"
[ -n "$SENSIBO_KEY" ] && written="$written, Sensibo__ApiKey"
[ -n "$SHELLY_KEY" ] && written="$written, Shelly__AuthKey"
[ -n "$SHELLY_HJEM_KEY" ] && written="$written, Shelly__Properties__hjem__AuthKey"
echo "Wrote $written from '$vault' to $target."
[ -n "$SENSIBO_KEY" ] || echo "No Sensibo--ApiKey in the vault: Sensibo__ApiKey in .env is unchanged."
[ -n "$SHELLY_KEY" ] || echo "No Shelly--AuthKey in the vault: Shelly__AuthKey in .env is unchanged."
