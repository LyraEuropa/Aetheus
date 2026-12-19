#!/bin/sh
# SPDX-License-Identifier: EUPL-1.2
# Agent-embedded release harness. This file is materialized from the installed agent assembly;
# the source checkout is data only and cannot replace the program that receives release secrets.
set -eu

# R-20: no failure is anonymous. Every refusal names its reason; a command that fails under set -e
# without one is still reported by the EXIT trap below with the stage it interrupted.
fail() { echo "$*" >&2; exit 1; }
STAGE="checking the release inputs"

ROOT="${AETHEUS_WORKING_DIR:-}"
# Each observability package publishes from its own pipeline under its own numbering: this harness
# promotes ONE package, the kind its pipeline names in AETHEUS_PACKAGE_KIND, and nothing else.
KIND="${AETHEUS_PACKAGE_KIND:-}"
# The pre-PLAN-002 set-wide PACKAGE_VERSION is gone with the set-wide flow: a leftover value in the
# environment is dropped, never honoured, so it cannot reach the publication harness.
unset PACKAGE_VERSION
PUBLISH_SCRIPT="${AETHEUS_TRUSTED_PUBLISH_SCRIPT:-}"
case "$KIND" in
  telemetry) PACKAGE_ID="Aetheus.Telemetry"; PACKAGE_FORMAT=nuget ;;
  web-analytics-dotnet) PACKAGE_ID="Aetheus.WebAnalytics"; PACKAGE_FORMAT=nuget ;;
  web-analytics-browser) PACKAGE_ID="@aetheus/web-analytics"; PACKAGE_FORMAT=npm ;;
  *)
    echo "AETHEUS_PACKAGE_KIND must be telemetry, web-analytics-dotnet or web-analytics-browser." >&2
    exit 2
    ;;
esac
test -d "$ROOT" || { echo "AETHEUS_WORKING_DIR is invalid." >&2; exit 2; }
test -f "$PUBLISH_SCRIPT" || { echo "Trusted publication harness is unavailable." >&2; exit 2; }

# The package is published under its own version (PLAN-002 C8): the one its pipeline read from the
# package's csproj or package.json and attested as packageVersion in the candidate's provenance.json.
# The candidate must also attest the kind this run asked for, so a pipeline cannot promote another
# package's candidate.
PROVENANCE="$ROOT/.package-candidate/$KIND/provenance.json"
test -f "$PROVENANCE" || { echo "The $KIND candidate has no provenance.json." >&2; exit 2; }
PACKAGE_VERSION_TO_PUBLISH="$(sed -n \
  's/^[[:space:]]*"packageVersion"[[:space:]]*:[[:space:]]*"\([^"]*\)".*$/\1/p' "$PROVENANCE")"
case "$PACKAGE_VERSION_TO_PUBLISH" in ''|*[!0-9A-Za-z.+-]*)
  echo "The $KIND candidate does not attest one valid packageVersion." >&2; exit 2 ;;
esac
ATTESTED_KIND="$(sed -n \
  's/^[[:space:]]*"packageKind"[[:space:]]*:[[:space:]]*"\([^"]*\)".*$/\1/p' "$PROVENANCE")"
test "$ATTESTED_KIND" = "$KIND" || {
  echo "The candidate in .package-candidate/$KIND attests the kind '$ATTESTED_KIND', not $KIND." >&2; exit 2;
}
echo "Release: $PACKAGE_ID $PACKAGE_VERSION_TO_PUBLISH."
test -n "${AETHEUS_NUGET_SIGNING_PFX_BASE64:-}" || {
  echo "AETHEUS_NUGET_SIGNING_PFX_BASE64 is required." >&2; exit 1;
}
test -n "${AETHEUS_NUGET_SIGNING_PFX_PASSWORD:-}" || {
  echo "AETHEUS_NUGET_SIGNING_PFX_PASSWORD is required." >&2; exit 1;
}
test -n "${AETHEUS_NUGET_SIGNING_CERTIFICATE_FINGERPRINT:-}" || {
  echo "AETHEUS_NUGET_SIGNING_CERTIFICATE_FINGERPRINT is required." >&2; exit 1;
}
EXPECTED_FINGERPRINT="$(printf '%s' "$AETHEUS_NUGET_SIGNING_CERTIFICATE_FINGERPRINT" \
  | tr '[:lower:]' '[:upper:]')"
case "$EXPECTED_FINGERPRINT" in *[!0-9A-F]*)
  echo "AETHEUS_NUGET_SIGNING_CERTIFICATE_FINGERPRINT must be hexadecimal." >&2; exit 1 ;;
esac
test "${#EXPECTED_FINGERPRINT}" -eq 64 || {
  echo "AETHEUS_NUGET_SIGNING_CERTIFICATE_FINGERPRINT must contain 64 characters." >&2; exit 1;
}

DOTNET="${DOTNET:-dotnet}"
command -v "$DOTNET" >/dev/null || fail "The .NET SDK executable '$DOTNET' is not available."
command -v openssl >/dev/null || fail "openssl is required to read the signing container."
# Resolve the pinned Node runtime from the agent's installation when PATH has none because this
# embedded harness must not execute checkout scripts. See
# docs/retrospectives/RET-001-erreurs-pipelines-aetheus.md.
if ! command -v node >/dev/null 2>&1; then
  for NODE_BIN_DIR in "${HOME:-${AETHEUS_AGENT_WORK_DIRECTORY:?HOME or AETHEUS_AGENT_WORK_DIRECTORY is required}}"/.aetheus/node-v*/bin
  do
    [ -x "$NODE_BIN_DIR/node" ] || continue
    PATH="$NODE_BIN_DIR:$PATH"
    export PATH
    break
  done
fi
command -v node >/dev/null || fail "node is required to rewrite the candidate attestations."
SECRET_DIR="$(mktemp -d)" || fail "No private temporary directory could be created."
cleanup() { rm -rf "$SECRET_DIR"; }
report_and_cleanup()
{
  EXIT_STATUS=$?
  cleanup
  if [ "$EXIT_STATUS" -ne 0 ]; then
    echo "The observability promotion stopped with exit code $EXIT_STATUS while $STAGE." >&2
  fi
}
trap report_and_cleanup EXIT
trap cleanup HUP INT TERM
umask 077

# R-20: the post-publication consumer restore targets the framework the packages ship, net11.0
# included. Run 3373 published Aetheus.Telemetry and only then failed on a host SDK 10.0.202
# (NETSDK1045). Refuse an SDK that cannot target them before anything is signed or published.
STAGE="checking the .NET SDK"
SDK_VERSION="$(cd "$SECRET_DIR" && "$DOTNET" --version)" \
  || fail "The .NET SDK at $DOTNET does not report its version."
SDK_MAJOR="${SDK_VERSION%%.*}"
case "$SDK_MAJOR" in ''|*[!0-9]*) fail "The .NET SDK at $DOTNET reports an unreadable version '$SDK_VERSION'." ;; esac
test "$SDK_MAJOR" -ge 11 || fail "The .NET SDK $SDK_VERSION at $DOTNET cannot target net11.0;" \
  "the consumer verification of the net11.0 packages needs .NET SDK 11 or later." \
  "Nothing was signed or published."
echo "Using .NET SDK $SDK_VERSION ($DOTNET)."

STAGE="reading the signing container"
printf '%s' "$AETHEUS_NUGET_SIGNING_PFX_BASE64" | base64 -d > "$SECRET_DIR/input.pfx" \
  || fail "AETHEUS_NUGET_SIGNING_PFX_BASE64 is not valid base64."

# PKCS#12 containers are routinely written with the format's historical ciphers (RC2-40-CBC and
# friends). OpenSSL 3 moved those to the legacy provider, so the default read fails with
#   Error outputting keys and certificates
#   ...:unsupported:...:Algorithm (RC2-40-CBC : 0)
# and the whole promotion dies on the container's transport encoding, not on anything about the key.
# Retry with -legacy, and ONLY for that: a wrong password, a corrupt file or any other openssl
# complaint still fails on the first attempt. This weakens nothing - the certificate is pinned by
# SHA-256 fingerprint a few lines below, and the packages are signed with RSA/SHA-256 either way.
read_signing_material() {
    if openssl pkcs12 -in "$SECRET_DIR/input.pfx" \
        -passin env:AETHEUS_NUGET_SIGNING_PFX_PASSWORD -nodes \
        -out "$SECRET_DIR/signing.pem" 2> "$SECRET_DIR/openssl.err"
    then
        return 0
    fi
    if ! grep -q "unsupported" "$SECRET_DIR/openssl.err"; then
        cat "$SECRET_DIR/openssl.err" >&2
        echo "The signing container could not be opened; not retrying." >&2
        return 1
    fi
    echo ">>> The signing container uses a legacy PKCS#12 cipher; reopening it with OpenSSL's legacy provider."
    openssl pkcs12 -in "$SECRET_DIR/input.pfx" \
        -passin env:AETHEUS_NUGET_SIGNING_PFX_PASSWORD -nodes -legacy \
        -out "$SECRET_DIR/signing.pem" \
      || { echo "The signing container could not be opened with the legacy provider either." >&2; return 1; }
}
read_signing_material || fail "The signing certificate and key could not be read."

# Re-exported with explicit modern PKCS#12 encryption so a legacy input is never propagated into the
# container `dotnet nuget sign` consumes.
openssl pkcs12 -export -in "$SECRET_DIR/signing.pem" -out "$SECRET_DIR/signing.pfx" -passout pass: \
  -certpbe AES-256-CBC -keypbe AES-256-CBC -macalg sha256 \
  || fail "The signing material could not be re-exported for dotnet nuget sign."
ACTUAL_FINGERPRINT="$(openssl x509 -in "$SECRET_DIR/signing.pem" -noout -fingerprint -sha256)" \
  || fail "The signing certificate fingerprint could not be read."
ACTUAL_FINGERPRINT="${ACTUAL_FINGERPRINT#*=}"
ACTUAL_FINGERPRINT="$(printf '%s' "$ACTUAL_FINGERPRINT" | tr -d ':' | tr '[:lower:]' '[:upper:]')"
test "$ACTUAL_FINGERPRINT" = "$EXPECTED_FINGERPRINT" || {
  echo "The signing certificate does not match the pinned fingerprint." >&2; exit 1;
}
TRUST_CONFIG="$SECRET_DIR/NuGet.Config"
cat > "$TRUST_CONFIG" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <trustedSigners>
    <author name="Aetheus Internal Package Signing">
      <certificate fingerprint="$EXPECTED_FINGERPRINT" hashAlgorithm="SHA256" allowUntrustedRoot="true" />
    </author>
  </trustedSigners>
</configuration>
EOF
unset AETHEUS_NUGET_SIGNING_PFX_BASE64 AETHEUS_NUGET_SIGNING_PFX_PASSWORD \
  AETHEUS_NUGET_SIGNING_CERTIFICATE_FINGERPRINT

verify_internal_nuget_signature()
{
  PACKAGE="$1"
  VERIFY_LOG="$SECRET_DIR/nuget-verify.log"
  if DOTNET_CLI_UI_LANGUAGE=en-US "$DOTNET" nuget verify "$PACKAGE" --all \
    --certificate-fingerprint "$EXPECTED_FINGERPRINT" \
    --configfile "$TRUST_CONFIG" > "$VERIFY_LOG" 2>&1
  then
    rm -f "$VERIFY_LOG"
    return 0
  fi

  # dotnet nuget verify on Linux validates against the SDK code-signing root bundle before
  # applying trustedSigners. A deliberately self-signed, fingerprint-pinned internal author
  # therefore exits 1 with only NU3018/NU3042 even when the CMS signature is otherwise valid.
  # Accept exactly that fail-closed condition; every other verification diagnostic remains fatal.
  VERIFY_CODES="$(grep -o 'NU[0-9][0-9][0-9][0-9]' "$VERIFY_LOG" | sort -u)"
  EXPECTED_CODES="$(printf '%s\n%s' NU3018 NU3042)"
  if [ "$VERIFY_CODES" = "$EXPECTED_CODES" ] \
    && grep -F "Fingerprint (SHA-256):" "$VERIFY_LOG" >/dev/null \
    && grep -F "$EXPECTED_FINGERPRINT" "$VERIFY_LOG" >/dev/null \
    && grep -F "Signature type: Author" "$VERIFY_LOG" >/dev/null \
    && grep -F "UntrustedRoot: self-signed certificate" "$VERIFY_LOG" >/dev/null
  then
    echo "Package signature matches the pinned internal self-signed author certificate."
    rm -f "$VERIFY_LOG"
    return 0
  fi

  cat "$VERIFY_LOG" >&2
  return 1
}

sign_candidate()
{
  OUT="$ROOT/.package-candidate/$KIND"
  PACKAGE="$OUT/$PACKAGE_ID.$PACKAGE_VERSION_TO_PUBLISH.nupkg"
  STAGE="signing the $KIND candidate"
  test -f "$PACKAGE" || fail "The $KIND candidate has no $PACKAGE_ID.$PACKAGE_VERSION_TO_PUBLISH.nupkg."
  (cd "$OUT" && sha256sum --check SHA256SUMS) \
    || fail "The $KIND candidate does not match its SHA256SUMS; it was altered after its build."
  "$DOTNET" nuget sign "$PACKAGE" \
    --certificate-path "$SECRET_DIR/signing.pfx" \
    --certificate-password "" \
    --timestamper "http://timestamp.digicert.com" \
    || fail "dotnet nuget sign failed for the $KIND candidate."
  verify_internal_nuget_signature "$PACKAGE" \
    || fail "The freshly signed $KIND candidate does not verify against the pinned author certificate."
}

if [ "$PACKAGE_FORMAT" = nuget ]
then
  sign_candidate

  # Signing changes the NuGet bytes. Rebuild the attestation and checksums in the trusted boundary
  # before any registry mutation, preserving the candidate's source identity.
  OUT="$ROOT/.package-candidate/$KIND"
  STAGE="rewriting the $KIND attestation after signing"
  node - "$OUT/provenance.json" <<'NODE' || fail "The $KIND provenance.json could not be rewritten after signing."
const fs = require("node:fs");
const crypto = require("node:crypto");
const [output] = process.argv.slice(2);
const directory = output.slice(0, output.lastIndexOf("/"));
const provenance = JSON.parse(fs.readFileSync(output, "utf8"));
provenance.artifacts = fs.readdirSync(directory)
  .filter(name => /\.(nupkg|tgz|js|sri|json)$/.test(name) && name !== "provenance.json")
  .sort()
  .map(name => ({
    name,
    sha256: crypto.createHash("sha256")
      .update(fs.readFileSync(`${directory}/${name}`)).digest("hex")
  }));
fs.writeFileSync(output, `${JSON.stringify(provenance, null, 2)}\n`);
NODE
  (cd "$OUT" && find . -maxdepth 1 -type f \
    ! -name SHA256SUMS ! -name source-commit -print \
    | sort | while IFS= read -r file; do sha256sum "$file"; done > SHA256SUMS) \
    || fail "The $KIND SHA256SUMS could not be rewritten after signing."
else
  STAGE="checking the $KIND candidate"
  (cd "$ROOT/.package-candidate/$KIND" && sha256sum --check SHA256SUMS) \
    || fail "The $KIND candidate does not match its SHA256SUMS; it was altered after its build."
fi

# Conflict/readability preflight of the package before the first write. Immutable identical versions
# are accepted and conflicting bytes always fail closed, so an interrupted publication converges on a
# rerun. Signing is timestamped, so a rerun re-signs the same content into different bytes: the
# publication harness accepts an already-published NuGet version only when its signature verifies
# against the pinned author AND every entry but .signature.p7s is identical to the candidate's (R-20).
STAGE="preflighting $KIND against the registry"
AETHEUS_PUBLISH_PREFLIGHT_ONLY=true PACKAGE_VERSION="$PACKAGE_VERSION_TO_PUBLISH" \
  AETHEUS_NUGET_SIGNING_CERTIFICATE_FINGERPRINT="$EXPECTED_FINGERPRINT" \
  WORKSPACE="$ROOT" DOTNET="$DOTNET" \
  sh "$PUBLISH_SCRIPT" "$KIND" \
  || fail "The registry preflight refused $PACKAGE_ID $PACKAGE_VERSION_TO_PUBLISH; nothing was published."
STAGE="publishing $KIND"
PACKAGE_VERSION="$PACKAGE_VERSION_TO_PUBLISH" \
  AETHEUS_NUGET_SIGNING_CERTIFICATE_FINGERPRINT="$EXPECTED_FINGERPRINT" \
  WORKSPACE="$ROOT" DOTNET="$DOTNET" sh "$PUBLISH_SCRIPT" "$KIND" \
  || fail "Publishing $PACKAGE_ID $PACKAGE_VERSION_TO_PUBLISH failed; a rerun converges on what is already published."
unset EXPECTED_FINGERPRINT
echo "$PACKAGE_ID $PACKAGE_VERSION_TO_PUBLISH is published and byte-verified."
