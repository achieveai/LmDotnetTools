#!/usr/bin/env bash
# Installs a published build as releases/<cli|host>/<name> and points $REVIEWD_HOME/<cli|host> at it.
#   deploy.sh cli  <publish dir> <name>     # name: the commit it was built from
#   deploy.sh host <publish dir> <name>
# Stop the matching process first, then start it again with start-batch.sh or start-host.sh.
# Rollback: ln -sfn releases/<kind>/<older name> "$REVIEWD_HOME/<kind>", then restart.
# A host build that changes the database schema needs every database user stopped and a checked backup
# before its first start, and that backup restored before an older host starts: RUNBOOK.md, step 10.
# A host deploy refuses while any process holds the database: one already running would not notice the change.
set -euo pipefail
source "$(dirname "$(readlink -f "$0")")/env.sh"
kind=$1 src=$2 name=$3
case $kind in
    cli | host) ;;
    *) echo "kind must be cli or host"; exit 2 ;;
esac
if [ "$kind" = host ]; then
    command -v fuser >/dev/null || { echo "fuser (psmisc) is needed to check the database is free" >&2; exit 1; }
    holders=$(fuser "$REVIEWD_HOME"/data/host/conversations.db* 2>/dev/null | xargs -n1 | sort -u | xargs) || true
    if [ -n "$holders" ]; then
        echo "stop every process that holds data/host/conversations.db first: pid $holders" >&2
        exit 1
    fi
fi
rel=$REVIEWD_HOME/releases/$kind/$name
if [ -e "$rel" ]; then
    echo "$rel already exists"
    exit 1
fi
mkdir -p "$rel"
cp -a "$src/." "$rel/"
if [ "$kind" = host ]; then
    # Data and the deployed config stay in data/host; the published defaults are dropped from the copy.
    for item in logs workflow-index chat-modes workspaces appsettings.json appsettings.Development.json; do
        rm -rf -- "${rel:?}/$item"
        ln -s "$REVIEWD_HOME/data/host/$item" "$rel/$item"
    done
fi
ln -sfn "releases/$kind/$name" "$REVIEWD_HOME/$kind"
echo "$kind -> releases/$kind/$name"
