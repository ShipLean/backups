#!/usr/bin/env bash
# Everything CI checks about the code: restore, a Release build with warnings as errors, then every test. Needs Docker.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."

# As on a server.
export TZ=UTC PGTZ=UTC

dotnet restore Backups.slnx
dotnet build Backups.slnx -c Release --no-restore -m:4
dotnet test Backups.slnx -c Release --no-build
