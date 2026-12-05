#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 2 ]]; then
  echo "Usage: $0 <archive.tar.gz> <agent|desktop>" >&2
  exit 2
fi

archive="$1"
kind="$2"
script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
worker_entitlements="$script_dir/macos/MateMCP.CodeModeWorker.entitlements"

case "$kind" in
  agent|desktop) ;;
  *) echo "Unsupported package kind: $kind" >&2; exit 2 ;;
esac

: "${MATEMCP_MACOS_P12_BASE64:?MATEMCP_MACOS_P12_BASE64 is required}"
: "${MATEMCP_MACOS_P12_PASSWORD:?MATEMCP_MACOS_P12_PASSWORD is required}"
: "${MATEMCP_APPLE_ID:?MATEMCP_APPLE_ID is required}"
: "${MATEMCP_APPLE_APP_PASSWORD:?MATEMCP_APPLE_APP_PASSWORD is required}"
: "${MATEMCP_APPLE_TEAM_ID:?MATEMCP_APPLE_TEAM_ID is required}"

work="$(mktemp -d "${TMPDIR:-/tmp}/matemcp-sign.XXXXXX")"
keychain="$work/matemcp-signing.keychain-db"
keychain_password="$(openssl rand -hex 24)"
p12="$work/developer-id.p12"
package="$work/package"
notary_zip="$work/notarize.zip"

cleanup() {
  security delete-keychain "$keychain" >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT

mkdir -p "$package"
tar -xzf "$archive" -C "$package"
printf '%s' "$MATEMCP_MACOS_P12_BASE64" | base64 -D > "$p12"

security create-keychain -p "$keychain_password" "$keychain"
security set-keychain-settings -lut 21600 "$keychain"
security unlock-keychain -p "$keychain_password" "$keychain"
security import "$p12" -k "$keychain" -P "$MATEMCP_MACOS_P12_PASSWORD" -T /usr/bin/codesign -T /usr/bin/security
security set-key-partition-list -S apple-tool:,apple:,codesign: -s -k "$keychain_password" "$keychain"

identity="$(security find-identity -v -p codesigning "$keychain" | awk '/Developer ID Application/ {print $2; exit}')"
if [[ -z "$identity" ]]; then
  echo "No Developer ID Application identity was found in the supplied certificate." >&2
  exit 1
fi

sign_binary() {
  local path="$1"
  local identifier="$2"
  [[ -f "$path" ]] || return 0
  codesign --force --options runtime --timestamp --identifier "$identifier" --keychain "$keychain" --sign "$identity" "$path"
  codesign --verify --strict --verbose=2 "$path"
  codesign -dv --verbose=4 "$path" 2>&1 | grep -Fq "Identifier=$identifier"
  if codesign -dv --verbose=4 "$path" 2>&1 | grep -Fq 'TeamIdentifier=not set'; then
    echo "Developer ID signed artifact unexpectedly has no TeamIdentifier: $path" >&2
    exit 1
  fi
}

sign_binary "$package/payload/MateMCP.Agent" "com.matemcp.agent"
sign_binary "$package/payload/MateMCP.ScreenCaptureKitHelper" "com.matemcp.agent.screencapturekit"
sign_binary "$package/agent-payload/MateMCP.Agent" "com.matemcp.agent"
sign_binary "$package/agent-payload/MateMCP.ScreenCaptureKitHelper" "com.matemcp.agent.screencapturekit"

sign_worker_app() {
  local bundle="$1"
  local executable="$bundle/Contents/MacOS/MateMCP.CodeModeWorker"
  local bundle_id
  local signature
  local team_id
  local entitlement_dump="$work/worker-entitlements-output.txt"
  local entitlement_plist="$work/worker-entitlements.plist"

  [[ -d "$bundle" && -f "$executable" ]] || {
    echo "Required macOS Code Mode Worker app bundle is missing: $bundle" >&2
    exit 1
  }
  bundle_id="$(defaults read "$bundle/Contents/Info" CFBundleIdentifier)"
  if [[ "$bundle_id" != "com.matemcp.agent.codemode.worker" ]]; then
    echo "Unexpected Code Mode Worker bundle identifier: $bundle_id" >&2
    exit 1
  fi

  codesign --force --options runtime --timestamp --identifier "$bundle_id" \
    --entitlements "$worker_entitlements" --keychain "$keychain" --sign "$identity" "$bundle"
  codesign --verify --deep --strict --verbose=2 "$bundle"
  signature="$(codesign -dv --verbose=4 "$executable" 2>&1)"
  grep -Fq "Identifier=$bundle_id" <<< "$signature"
  team_id="$(sed -n 's/^TeamIdentifier=//p' <<< "$signature" | head -1)"
  if [[ "$team_id" != "$MATEMCP_APPLE_TEAM_ID" ]]; then
    echo "Code Mode Worker TeamIdentifier does not match the notarization team: $team_id" >&2
    exit 1
  fi

  codesign -d --entitlements :- "$executable" > "$entitlement_dump" 2>&1
  sed -n '/^<?xml/,/<\/plist>/p' "$entitlement_dump" > "$entitlement_plist"
  python3 - "$entitlement_plist" <<'PY'
import plistlib
import sys
with open(sys.argv[1], "rb") as stream:
    actual = plistlib.load(stream)
expected = {
    "com.apple.security.app-sandbox": True,
    "com.apple.security.cs.allow-jit": True,
}
if actual != expected:
    raise SystemExit(f"Unexpected Code Mode Worker entitlements: {actual!r}")
PY
}

worker_app=""
if [[ "$kind" == "agent" ]]; then
  worker_app="$package/payload/MateMCP.CodeModeWorker.app"
else
  worker_app="$package/agent-payload/MateMCP.CodeModeWorker.app"
fi
sign_worker_app "$worker_app"

app=""
if [[ "$kind" == "desktop" ]]; then
  app="$(find "$package/companion-payload" -maxdepth 1 -type d -name '*.app' -print -quit)"
  if [[ -z "$app" ]]; then
    echo "Companion app bundle was not found in Desktop package." >&2
    exit 1
  fi
  codesign --force --deep --options runtime --timestamp --preserve-metadata=entitlements --keychain "$keychain" --sign "$identity" "$app"
  codesign --verify --deep --strict --verbose=2 "$app"
  bundle_id="$(defaults read "$app/Contents/Info" CFBundleIdentifier)"
  if [[ "$bundle_id" != "com.matemcp.agent.companion" ]]; then
    echo "Unexpected Companion bundle identifier: $bundle_id" >&2
    exit 1
  fi
fi

# Notarize all signed code as a single ZIP, then staple both app bundles when
# present so Gatekeeper can validate them offline after installation.
ditto -c -k --sequesterRsrc --keepParent "$package" "$notary_zip"
xcrun notarytool submit "$notary_zip" \
  --apple-id "$MATEMCP_APPLE_ID" \
  --password "$MATEMCP_APPLE_APP_PASSWORD" \
  --team-id "$MATEMCP_APPLE_TEAM_ID" \
  --wait

xcrun stapler staple "$worker_app"
xcrun stapler validate "$worker_app"
if [[ -n "$app" ]]; then
  xcrun stapler staple "$app"
  xcrun stapler validate "$app"
fi

rm -f "$archive"
tar -czf "$archive" -C "$package" .

echo "Signed and notarized $archive ($kind)."
