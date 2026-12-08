#!/bin/sh
set -eu
project_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
workspace_dir=$(dirname "$(dirname "$project_dir")")
if [ -x "$workspace_dir/work/dotnet/dotnet" ]; then
    export DOTNET_CLI_HOME="$workspace_dir/work"
    export NUGET_PACKAGES="$workspace_dir/work/packages"
    export DOTNET_CLI_TELEMETRY_OPTOUT=1
    export DOTNET_GENERATE_ASPNET_CERTIFICATE=false
    exec "$workspace_dir/work/dotnet/dotnet" run --project "$project_dir/Ginga.csproj" --artifacts-path "$workspace_dir/work/artifacts"
fi
exec dotnet run --project "$project_dir/Ginga.csproj"
