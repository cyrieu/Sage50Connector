#!/usr/bin/env bash
# Build on the Windows VM, sign on this machine (Linux box or Mac), and move
# artifacts through a PRIVATE Azure Storage blob container using short-lived,
# single-blob SAS URLs. Every VM step runs through Azure VM run-command
# (RunPowerShellScript, as SYSTEM), so no SSH or open inbound port is needed.
# Azure credentials never need to be stored on the VM.
#
# Prerequisites on the machine running this script:
#   az (signed in with access to both subscriptions), jsign, java, aws, zip,
#   jq, curl, shasum/sha256sum, perl
#
# Env (defaults point at the Rutter lab VM and signing account):
#   SAGE50_VM_SUBSCRIPTION          (default 7e808833-40dc-4e9f-8f43-863b83f6320b)
#   SAGE50_VM_RESOURCE_GROUP        (default microsoftgreatplains_group)
#   SAGE50_VM_NAME                  (default microsoftgreatplains)
#   SAGE50_RELEASE_STORAGE_ACCOUNT  (default sage50release<first 6 hex of VM sub>)
#   SAGE50_RELEASE_CONTAINER        (default releases)
#   SAGE50_SIGNING_SUBSCRIPTION     (default b9e10025-f93a-4383-9d47-c6d37f072ad2)
#   SAGE50_SIGNING_ENDPOINT         (default https://eus.codesigning.azure.net/)
#   SAGE50_SIGNING_ACCOUNT          (default RutterSigning)
#   SAGE50_SIGNING_CERTIFICATE_PROFILE (default DynamicsCertificate)
#   AWS_PROFILE                     (default ai-s3-publisher)
#   SAGE50_TSA_URL                  RFC 3161 timestamp server for jsign
#                                   (default https://timestamp.sectigo.com; jsign's
#                                   default is plain HTTP, which some hosts block)
# Optional:
#   SAGE50_SKIP_PUBLISH=1           skip S3 publish (sign-only)
#   SAGE50_RELEASE_NOTES            notes field in release.json
#   SAGE50_MIN_VERSION              min_version in release.json (default 1.0.0)
#   SAGE50_PUBLISH_BUCKET / SAGE50_PUBLISH_REGION  (see publish-release.sh)
#   SAGE50_VM_PROBE_ONLY=1          only run a trivial VM probe and exit
#   SAGE50_BUILD_ONLY=1             stop, build origin/master on the VM, round-trip
#                                   the unsigned EXE through blob staging, then exit
#                                   (no signing, no publish, no release dir)
#
# Azure auth: if SAGE50_AZURE_SP_FILE (default
# /home/box/secrets/azure-sp/sage50-release-ai.json, keys appId/password/tenant)
# exists, az runs in an isolated AZURE_CONFIG_DIR (default
# ~/.azure-sage50-sp) signed in as that service principal; otherwise the
# current az login is used.
set -euo pipefail
set +x

script_dir=$(cd "$(dirname "$0")" && pwd)
repo_root=$(cd "$script_dir/../../../.." && pwd)

vm_sub="${SAGE50_VM_SUBSCRIPTION:-7e808833-40dc-4e9f-8f43-863b83f6320b}"
vm_rg="${SAGE50_VM_RESOURCE_GROUP:-microsoftgreatplains_group}"
vm_name="${SAGE50_VM_NAME:-microsoftgreatplains}"
storage_account="${SAGE50_RELEASE_STORAGE_ACCOUNT:-sage50release${vm_sub:0:6}}"
container="${SAGE50_RELEASE_CONTAINER:-releases}"
subscription="${SAGE50_SIGNING_SUBSCRIPTION:-b9e10025-f93a-4383-9d47-c6d37f072ad2}"
endpoint="${SAGE50_SIGNING_ENDPOINT:-https://eus.codesigning.azure.net/}"
alias="${SAGE50_SIGNING_ACCOUNT:-RutterSigning}/${SAGE50_SIGNING_CERTIFICATE_PROFILE:-DynamicsCertificate}"
tsa_url="${SAGE50_TSA_URL:-https://timestamp.sectigo.com}"
export AWS_PROFILE="${AWS_PROFILE:-ai-s3-publisher}"

sp_file="${SAGE50_AZURE_SP_FILE:-/home/box/secrets/azure-sp/sage50-release-ai.json}"
if [ -f "$sp_file" ]; then
  export AZURE_CONFIG_DIR="${AZURE_CONFIG_DIR:-$HOME/.azure-sage50-sp}"
  if ! az account show -o none 2>/dev/null; then
    echo "signing in to Azure as service principal from $sp_file (isolated AZURE_CONFIG_DIR)"
    az login --service-principal \
      -u "$(jq -r .appId "$sp_file")" -p "$(jq -r .password "$sp_file")" \
      --tenant "$(jq -r .tenant "$sp_file")" -o none --only-show-errors
  fi
fi

for command in az perl curl jq; do
  command -v "$command" >/dev/null || { echo "missing required command: $command" >&2; exit 1; }
done
if command -v shasum >/dev/null; then sha256() { shasum -a 256 "$1" | awk '{print $1}'; }
else sha256() { sha256sum "$1" | awk '{print $1}'; }; fi

work=$(mktemp -d)
run_id="$(date -u +%Y%m%dT%H%M%SZ)-$$"
storage_ready=0
storage_key=
cleanup() {
  unset signing_token 2>/dev/null || true
  if [ "$storage_ready" = 1 ]; then
    if az storage blob delete-batch --account-name "$storage_account" --account-key "$storage_key" \
         --source "$container" --pattern "$run_id/*" --only-show-errors >/dev/null 2>&1; then
      echo "cleaned up release blobs under $container/$run_id/"
    else
      echo "warning: could not delete blobs under $container/$run_id/ (lifecycle rule removes them within 1 day)" >&2
    fi
  fi
  rm -rf "$work"
}
trap cleanup EXIT

# --- run-command plumbing -------------------------------------------------
# vm_run <body.ps1> [Name=Value ...]
# Wraps a PowerShell body with a SYSTEM-safe prologue (git safe.directory via
# env, git on PATH, no progress bars) and an exit marker, converts to CRLF,
# runs it with az vm run-command invoke, prints stdout/stderr, and fails unless
# the marker reports exit 0. Parameter values (SAS URLs) are never echoed.
# Parameters must be cmd.exe-safe (no '&', spaces or quotes); SAS URLs are hex-encoded.
VM_OUT=
vm_run() {
  local body=$1; shift
  local ps="$work/step-$RANDOM.ps1" json="$work/out-$RANDOM.json"
  {
    echo 'param([string]$SasHex = "", [string]$Path = "", [string]$Sha256 = "")'
    cat <<'PS'
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
# run-command runs as SYSTEM: trust the repo without touching global git config.
$env:GIT_CONFIG_COUNT = '1'
$env:GIT_CONFIG_KEY_0 = 'safe.directory'
$env:GIT_CONFIG_VALUE_0 = '*'
$env:Path = 'C:\Program Files\Git\cmd;' + $env:Path
$rc = 0
# SAS URLs arrive hex-encoded: run-command passes parameters through cmd.exe,
# which would split a raw URL at every '&'.
$SasUrl = ''
if ($SasHex) {
  $bytes = for ($i = 0; $i -lt $SasHex.Length; $i += 2) { [Convert]::ToByte($SasHex.Substring($i, 2), 16) }
  $SasUrl = [Text.Encoding]::ASCII.GetString([byte[]]$bytes)
}
try {
PS
    cat "$body"
    cat <<'PS'
} catch {
  Write-Output ('STEP ERROR: ' + $_.Exception.Message)
  if ($rc -eq 0) { $rc = 1 }
}
Write-Output ('__SAGE50_EXIT__=' + $rc)
PS
  } | perl -pe 's/\r?\n/\r\n/' > "$ps"

  local args=()
  [ $# -gt 0 ] && args=(--parameters "$@")
  local attempt err
  for attempt in $(seq 1 40); do
    if az vm run-command invoke --subscription "$vm_sub" -g "$vm_rg" -n "$vm_name" \
         --command-id RunPowerShellScript --scripts @"$ps" ${args[@]+"${args[@]}"} \
         -o json --only-show-errors > "$json" 2> "$work/err"; then
      break
    fi
    err=$(cat "$work/err")
    case "$err" in
      *Conflict*|*"in progress"*|*"another operation"*) sleep 15 ;;
      *) printf '%s\n' "$err" | sed -E 's/(sig|skoid|sktid)=[^& ]*/\1=REDACTED/g' >&2; return 1 ;;
    esac
    [ "$attempt" = 40 ] && { echo "run-command stayed locked; the extension is probably wedged" >&2; return 1; }
  done
  local out errout rc
  out=$(jq -r '[.value[] | select(.code | test("StdOut"))][0].message // ""' "$json" | tr -d '\r')
  errout=$(jq -r '[.value[] | select(.code | test("StdErr"))][0].message // ""' "$json" | tr -d '\r')
  printf '%s\n' "$out" | grep -v '^__SAGE50_EXIT__=' | sed 's/^/  [vm] /' || true
  [ -z "$errout" ] || printf '%s\n' "$errout" | sed 's/^/  [vm stderr] /' >&2
  rc=$(printf '%s\n' "$out" | sed -n 's/^__SAGE50_EXIT__=\([0-9-]*\).*/\1/p' | tail -1)
  [ "$rc" = 0 ] || { echo "VM step failed (exit=${rc:-missing marker})" >&2; return 1; }
  VM_OUT=$out
}

# vm_script <repo-script.ps1>: embed the local copy of a repo script (same
# commit as HEAD) and run it in a child powershell on the VM, propagating its
# exit code (a thrown error in the child gives exit 1).
vm_script() {
  local b64 body="$work/embed-$RANDOM.ps1"
  b64=$(base64 < "$1" | tr -d '\n')
  cat > "$body" <<PS
  \$tmp = Join-Path \$env:TEMP ('sage50-' + [guid]::NewGuid().ToString() + '.ps1')
  [IO.File]::WriteAllBytes(\$tmp, [Convert]::FromBase64String('$b64'))
  \$ErrorActionPreference = 'Continue'
  & powershell.exe -NoProfile -ExecutionPolicy Bypass -File \$tmp 2>&1 | ForEach-Object { "\$_" }
  \$rc = \$LASTEXITCODE
  Remove-Item \$tmp -Force -ErrorAction SilentlyContinue
PS
  vm_run "$body"
}

body_probe="$work/probe.ps1"
cat > "$body_probe" <<'PS'
  Write-Output ('whoami: ' + (whoami))
  Write-Output ('HEAD: ' + (git -C C:\src\Sage50Connector rev-parse --short HEAD))
  Write-Output ('origin: ' + (git -C C:\src\Sage50Connector remote get-url origin))
  Write-Output ('curl.exe: ' + [bool](Get-Command curl.exe -ErrorAction SilentlyContinue))
PS

body_download="$work/download.ps1"   # blob -> VM path, verify sha
cat > "$body_download" <<'PS'
  if (Get-Command curl.exe -ErrorAction SilentlyContinue) {
    & curl.exe -fsS --retry 3 -o $Path $SasUrl
    if ($LASTEXITCODE -ne 0) { throw "download failed (curl exit $LASTEXITCODE)" }
  } else {
    Invoke-WebRequest -UseBasicParsing -Uri $SasUrl -OutFile $Path
  }
  $h = (Get-FileHash $Path -Algorithm SHA256).Hash
  if ($Sha256 -and ($h -ne $Sha256.ToUpper())) { throw "sha256 mismatch on VM for $Path ($h)" }
  Write-Output ('DOWNLOADED ' + $Path + ' sha256=' + $h)
PS

body_upload="$work/upload.ps1"       # VM path -> blob, print sha
cat > "$body_upload" <<'PS'
  if (-not (Test-Path $Path)) { throw "not found: $Path" }
  if (Get-Command curl.exe -ErrorAction SilentlyContinue) {
    & curl.exe -fsS --retry 3 -X PUT -H 'x-ms-blob-type: BlockBlob' -T $Path $SasUrl
    if ($LASTEXITCODE -ne 0) { throw "upload failed (curl exit $LASTEXITCODE)" }
  } else {
    Invoke-WebRequest -UseBasicParsing -Method Put -Headers @{ 'x-ms-blob-type' = 'BlockBlob' } -InFile $Path -Uri $SasUrl | Out-Null
  }
  Write-Output ('UPLOADED_SHA256=' + (Get-FileHash $Path -Algorithm SHA256).Hash)
PS

if [ "${SAGE50_VM_PROBE_ONLY:-0}" = 1 ]; then
  vm_run "$body_probe"
  exit 0
fi

# --- release preflight (same checks as release-via-ssh.sh) -----------------
command -v jsign >/dev/null || { echo "missing required command: jsign" >&2; exit 1; }
[ -z "$(git -C "$repo_root" status --porcelain)" ] || {
  echo 'working tree is not clean; commit or stash changes before releasing' >&2; exit 1; }
git -C "$repo_root" fetch -q origin '+refs/heads/master:refs/remotes/origin/master'
expected_head=$(git -C "$repo_root" rev-parse HEAD)
expected_remote_head=$(git -C "$repo_root" rev-parse origin/master)
build_only="${SAGE50_BUILD_ONLY:-0}"
if [ "$build_only" = 1 ]; then
  expected_short=$(git -C "$repo_root" rev-parse --short origin/master)
else
  [ "$expected_head" = "$expected_remote_head" ] || {
    echo 'HEAD does not match origin/master; push the intended release first' >&2; exit 1; }
  expected_short=$(git -C "$repo_root" rev-parse --short HEAD)
fi
release_dir="$repo_root/artifacts/sage50-release-$expected_short"
[ ! -e "$release_dir" ] || {
  echo "release already exists and will not be overwritten: $release_dir" >&2; exit 1; }

props="$repo_root/Version.props"
assembly_info="$repo_root/Properties/AssemblyInfo.cs"
asm_version=$(sed -n 's/.*<Sage50ConnectorVersion>\([^<]*\)<\/Sage50ConnectorVersion>.*/\1/p' "$props" | head -1 | tr -d '[:space:]')
msi_version=$(sed -n 's/.*<Sage50ConnectorMsiVersion>\([^<]*\)<\/Sage50ConnectorMsiVersion>.*/\1/p' "$props" | head -1 | tr -d '[:space:]')
[ -n "$asm_version" ] && [ -n "$msi_version" ] || { echo 'could not read versions from Version.props' >&2; exit 1; }
grep -q "AssemblyFileVersion(\"$asm_version\")" "$assembly_info" || {
  echo "AssemblyInfo.cs FileVersion must match Version.props ($asm_version)" >&2; exit 1; }
grep -q "AssemblyVersion(\"$asm_version\")" "$assembly_info" || {
  echo "AssemblyInfo.cs AssemblyVersion must match Version.props ($asm_version)" >&2; exit 1; }
echo "Releasing version $msi_version (assembly $asm_version) @ $expected_short via run-command on $vm_name"

if [ "$build_only" != 1 ] && [ "${SAGE50_SKIP_PUBLISH:-0}" != "1" ]; then
  for command in aws zip; do
    command -v "$command" >/dev/null || {
      echo "$command required to publish (or set SAGE50_SKIP_PUBLISH=1 for sign-only)" >&2; exit 1; }
  done
  # Static AWS_* env keys would override the profile; publish uses the profile only.
  env -u AWS_ACCESS_KEY_ID -u AWS_SECRET_ACCESS_KEY -u AWS_SESSION_TOKEN \
    aws sts get-caller-identity --query Arn --output text >/dev/null || {
    echo "AWS profile $AWS_PROFILE is not usable" >&2; exit 1; }
fi

# Signing token first: fail before touching the VM if signing access is missing.
signing_token=
if [ "$build_only" != 1 ]; then
  # The token is tenant-scoped; signing rights come from the Certificate Profile
  # Signer role. Pass the subscription only when this identity can see it.
  sub_args=()
  if az account show --subscription "$subscription" -o none 2>/dev/null; then sub_args=(--subscription "$subscription"); fi
  signing_token=$(az account get-access-token ${sub_args[@]+"${sub_args[@]}"} \
    --resource https://codesigning.azure.net --query accessToken --output tsv)
  [ -n "$signing_token" ] || { echo 'could not get an Azure Trusted Signing token' >&2; exit 1; }
fi

# --- private staging storage (idempotent) ---------------------------------
location=$(az vm show --subscription "$vm_sub" -g "$vm_rg" -n "$vm_name" --query location -o tsv)
if ! az storage account show --subscription "$vm_sub" -g "$vm_rg" -n "$storage_account" -o none 2>/dev/null; then
  echo "creating private storage account $storage_account in $vm_rg ($location)"
  az storage account create --subscription "$vm_sub" -g "$vm_rg" -n "$storage_account" -l "$location" \
    --sku Standard_LRS --kind StorageV2 --https-only true --min-tls-version TLS1_2 \
    --allow-blob-public-access false -o none --only-show-errors
  az storage account management-policy create --subscription "$vm_sub" -g "$vm_rg" \
    --account-name "$storage_account" -o none --only-show-errors --policy '{"rules":[{"enabled":true,"name":"delete-release-staging","type":"Lifecycle","definition":{"actions":{"baseBlob":{"delete":{"daysAfterModificationGreaterThan":1}}},"filters":{"blobTypes":["blockBlob"]}}}]}'
fi
storage_key=$(az storage account keys list --subscription "$vm_sub" -g "$vm_rg" -n "$storage_account" --query '[0].value' -o tsv)
az storage container create --account-name "$storage_account" --account-key "$storage_key" \
  -n "$container" --public-access off -o none --only-show-errors
storage_ready=1

sas() { # sas <blob> <perms>  (60-minute, single blob, HTTPS only)
  az storage blob generate-sas --account-name "$storage_account" --account-key "$storage_key" \
    -c "$container" -n "$run_id/$1" --permissions "$2" --https-only --full-uri -o tsv --only-show-errors \
    --expiry "$(date -u -d '+60 minutes' +%Y-%m-%dT%H:%MZ 2>/dev/null || date -u -v+60M +%Y-%m-%dT%H:%MZ)"
}
# vm_pull <vm path> <local file>: VM uploads to blob, we download, sha must match.
vm_pull() {
  local name wurl vm_sha sha
  name=$(basename "$2")
  wurl=$(sas "$name" cw)
  vm_run "$body_upload" "SasHex=$(hex "$wurl")" "Path=$1"
  vm_sha=$(printf '%s\n' "$VM_OUT" | sed -n 's/^UPLOADED_SHA256=\([0-9A-Fa-f]*\).*/\1/p' | tail -1)
  az storage blob download --account-name "$storage_account" --account-key "$storage_key" \
    -c "$container" -n "$run_id/$name" -f "$2" -o none --only-show-errors --overwrite --no-progress
  sha=$(sha256 "$2")
  [ "$(echo "$sha" | tr a-f A-F)" = "$(echo "$vm_sha" | tr a-f A-F)" ] || {
    echo "sha256 mismatch pulling $1 ($sha vs $vm_sha)" >&2; return 1; }
}
# vm_push <local file> <vm path>: we upload to blob, VM downloads, sha verified on VM.
vm_push() {
  local name rurl
  name="$(basename "$1").up"
  az storage blob upload --account-name "$storage_account" --account-key "$storage_key" \
    -c "$container" -n "$run_id/$name" -f "$1" -o none --only-show-errors --overwrite --no-progress
  rurl=$(sas "$name" r)
  vm_run "$body_download" "SasHex=$(hex "$rurl")" "Path=$2" "Sha256=$(sha256 "$1")"
}
hex() { printf '%s' "$1" | od -An -v -tx1 | tr -d ' \n'; }
sign() {
  jsign --storetype TRUSTEDSIGNING --keystore "$endpoint" --storepass "$signing_token" \
    --alias "$alias" --name 'Rutter Sage 50 Connector' \
    --tsaurl "$tsa_url" "$1"
}

repo_vm='C:\src\Sage50Connector'
echo '== stop connector for release'
vm_script "$script_dir/stop-for-release.ps1"
echo '== build on VM'
vm_script "$script_dir/build.ps1"
vm_run "$body_probe"
head=$(printf '%s\n' "$VM_OUT" | sed -n 's/^HEAD: \([0-9a-f]*\).*/\1/p' | tail -1)
[ "$head" = "$expected_short" ] || { echo "VM built unexpected commit: expected $expected_short, got $head" >&2; exit 1; }

if [ "$build_only" = 1 ]; then
  echo '== staging round trip (unsigned EXE: VM -> blob -> here -> blob -> VM temp)'
  vm_pull "$repo_vm\\bin\\Release\\Sage50Connector.exe" "$work/Sage50Connector.exe"
  vm_push "$work/Sage50Connector.exe" 'C:\Windows\Temp\sage50-roundtrip.exe'
  echo "BUILD + STAGING OK @ $expected_short (unsigned EXE sha256 $(sha256 "$work/Sage50Connector.exe"))"
  exit 0
fi

mkdir -p "$release_dir"
exe="$release_dir/Sage50Connector.exe"
msi="$release_dir/RutterSage50ConnectorSetup.msi"

echo '== sign EXE'
vm_pull "$repo_vm\\bin\\Release\\Sage50Connector.exe" "$exe"
sign "$exe"
vm_push "$exe" "$repo_vm\\bin\\Release\\Sage50Connector.exe.signed"
echo '== package MSI with signed EXE'
vm_script "$script_dir/package-signed-release.ps1"

echo '== sign MSI'
vm_pull "$repo_vm\\Sage50ConnectorSetup\\bin\\Release\\RutterSage50ConnectorSetup.msi" "$msi"
sign "$msi"
vm_push "$msi" "$repo_vm\\Sage50ConnectorSetup\\bin\\Release\\RutterSage50ConnectorSetup.msi.signed"
echo '== verify signatures on VM'
vm_script "$script_dir/finalize-signed-release.ps1"
unset signing_token

echo "EXE sha256: $(sha256 "$exe")"
echo "MSI sha256: $(sha256 "$msi")"
echo "SIGNED RELEASE OK: $release_dir (version $msi_version)"

if [ "${SAGE50_SKIP_PUBLISH:-0}" = "1" ]; then
  echo "Skipping S3 publish (SAGE50_SKIP_PUBLISH=1). Local artifacts only: $release_dir"
else
  env -u AWS_ACCESS_KEY_ID -u AWS_SECRET_ACCESS_KEY -u AWS_SESSION_TOKEN \
    "$script_dir/publish-release.sh" "$release_dir"
  echo "CUSTOMER RELEASE COMPLETE: signed + published version $msi_version"
  echo "Customers installing this build must re-approve the EXE in Sage 50."
fi
