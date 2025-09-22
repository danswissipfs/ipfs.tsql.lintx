#!/usr/bin/env bash
set -euo pipefail
RG="${1:?resource-group}"
PARAMS="${2:-infra/parameters.example.json}"

az deployment group create \
  --resource-group "$RG" \
  --template-file infra/aca-job.bicep \
  --parameters @"$PARAMS"