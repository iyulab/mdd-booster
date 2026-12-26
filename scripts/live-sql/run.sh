#!/usr/bin/env bash
# Applies generated SQL to real engines, which is what the unit tests cannot show: that it runs.
#
#   scripts/live-sql/run.sh postgres|sqlserver [image]
#
# For each model (the sample, and model.m3l.md here, which uses more of the language):
#   1. every generated file applies to an empty database;
#   2. every view reads;
#   3. a row that breaks a @check is refused;
#   4. the rename scripts do nothing to that database, and keep the rows of one that has the former names.
#
# Needs docker and the .NET SDK. Starts a container of its own and removes it; no port is published. The files are
# applied in whatever order succeeds (each may need another first), because the order is the schema tool's business.
set -euo pipefail
# Git Bash on Windows rewrites arguments that look like paths; the ones for the container are not paths of this machine.
docker() { MSYS_NO_PATHCONV=1 command docker "$@"; }

engine=${1:?postgres or sqlserver}
case $engine in
  postgres)  image=${2:-postgres:16-alpine};                          dialect=postgres; schema=public ;;
  sqlserver) image=${2:-mcr.microsoft.com/mssql/server:2022-latest}; dialect=tsql;     schema=dbo ;;
  *) echo "unknown engine: $engine" >&2; exit 2 ;;
esac

here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
work=$(mktemp -d)
container=mdd-live-sql-$engine-$$
password="Live-$(od -An -N12 -tx1 /dev/urandom | tr -d ' \n')"
trap 'docker rm -f "$container" >/dev/null 2>&1 || true; rm -rf "$work"' EXIT

fail() { echo "FAIL ($engine): $*" >&2; exit 1; }

# The generator of this tree, not one an earlier build left behind.
dotnet build -v q --nologo -c "${CONFIGURATION:-Release}" "$repo/src/MddBooster.Cli" > "$work/build.log" 2>&1 || { cat "$work/build.log" >&2; fail "the generator does not build"; }

# run <database>: the script on stdin, stopping at its first error.
if [ "$engine" = postgres ]; then
  docker run -d --name "$container" -e POSTGRES_PASSWORD="$password" "$image" >/dev/null
  run()    { docker exec -i "$container" psql -X -q -v ON_ERROR_STOP=1 -1 -U postgres -d "$1" -f - 2>&1; }
  scalar() { docker exec -i "$container" psql -X -q -v ON_ERROR_STOP=1 -tA -U postgres -d "$1" -c "$2" 2>&1; }
  # The image starts a server without TCP for its own set-up first; only the real one answers on it.
  ready()  { docker exec "$container" pg_isready -q -h 127.0.0.1 -U postgres; }
  admin=postgres
  views="SELECT quote_ident(schemaname) || '.' || quote_ident(viewname) FROM pg_views WHERE schemaname = '$schema'"
else
  docker run -d --name "$container" -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD="$password" "$image" >/dev/null
  sqlcmd() { docker exec -i -e SQLCMDPASSWORD="$password" "$container" /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -I -b -r 0 "$@" 2>&1; }
  run()    { sqlcmd -d "$1" -i /dev/stdin; }
  scalar() { sqlcmd -d "$1" -h -1 -W -Q "SET NOCOUNT ON; $2"; }
  ready()  { sqlcmd -l 2 -Q "SELECT 1" >/dev/null; }
  admin=master
  views="SELECT QUOTENAME(SCHEMA_NAME(schema_id)) + '.' + QUOTENAME(name) FROM sys.views WHERE is_ms_shipped = 0"
fi
for _ in $(seq 90); do ready && break; sleep 1; done
ready || { docker logs --tail 30 "$container" >&2; fail "the server did not start"; }

# generate <name> <model file>: into $work/<name>/{db,pre}
generate() {
  mkdir -p "$work/$1/mdd"
  cp "$2" "$work/$1/mdd/model.m3l.md"
  local project=""
  [ "$engine" = sqlserver ] && project=', "emitSqlProj": false, "emitRefreshScript": false'
  cat > "$work/$1/mdd/mdd.json" <<JSON
{ "sources": ["./model.m3l.md"], "targets": [
  { "type": "Sql", "dialect": "$dialect", "projectPath": "../db", "schema": "$schema", "preScriptsPath": "../pre",
    "emitEnumCheckConstraints": true, "emitForeignKeyIndexes": true$project } ] }
JSON
  dotnet run --no-build -c "${CONFIGURATION:-Release}" --project "$repo/src/MddBooster.Cli" -- build "$work/$1/mdd" > "$work/$1/build.log" 2>&1 \
    || { cat "$work/$1/build.log" >&2; fail "$1 does not build"; }
}

# apply <database> <directory>: every .sql below it, in passes, until all are applied or a pass applies none.
apply() {
  local pending=() next file progress
  while IFS= read -r file; do pending+=("$file"); done < <(find "$2" -name '*.sql' | sort)
  [ ${#pending[@]} -gt 0 ] || fail "nothing was generated in $2"
  local count=${#pending[@]}
  while [ ${#pending[@]} -gt 0 ]; do
    next=(); progress=0; : > "$work/errors"
    for file in "${pending[@]}"; do
      if run "$1" < "$file" > "$work/out"; then progress=1
      else next+=("$file"); { echo "--- ${file#"$work"/}"; cat "$work/out"; } >> "$work/errors"; fi
    done
    [ $progress = 1 ] || { cat "$work/errors" >&2; fail "${#pending[@]} of $count files do not apply"; }
    pending=(${next[@]+"${next[@]}"})
  done
  echo "  $count files applied"
}

read_views() {
  local names name count=0
  names=$(scalar "$1" "$views") || fail "$names"
  for name in $names; do
    scalar "$1" "SELECT COUNT(*) FROM (SELECT * FROM $name) v" > "$work/out" || { cat "$work/out" >&2; fail "$name does not read"; }
    count=$((count + 1))
  done
  [ $count -gt 0 ] || fail "no view was created"
  echo "  $count views read"
}

run_pre() {
  local file
  for file in "$2"/*.sql; do run "$1" < "$file" > "$work/out" || { cat "$work/out" >&2; fail "$(basename "$file") on $1"; }; done
}

create() { scalar "$admin" "CREATE DATABASE $1" >/dev/null; }

generate sample "$repo/samples/tables.m3l.md"
generate model "$here/model.m3l.md"
generate before "$here/before.m3l.md"

echo "$engine ($image)"
echo " samples/tables.m3l.md"
create sample; apply sample "$work/sample/db"; read_views sample

echo " scripts/live-sql/model.m3l.md"
create fresh
run_pre fresh "$work/model/pre"          # on an empty database there is nothing to rename
apply fresh "$work/model/db"; read_views fresh
run_pre fresh "$work/model/pre"          # nor on one that has the new names already

# The rules the model states (@check): a row that breaks one is refused by name, and one whose rule reads a null is not.
if [ "$engine" = postgres ]; then
  table=$schema.customer; columns="code, name, region"; rule=ck_customer_region
else
  table=$schema.Customer; columns="Code, Name, Region"; rule=CK_Customer_Region
fi
run fresh <<< "INSERT INTO $table ($columns) VALUES ('1', 'n', 'north'), ('2', 'n', NULL);" > "$work/out" || { cat "$work/out" >&2; fail "a row that keeps the rules is refused"; }
if run fresh <<< "INSERT INTO $table ($columns) VALUES ('3', 'n', 'none');" > "$work/out"; then fail "a row that breaks $rule is stored"; fi
grep -q "$rule" "$work/out" || { cat "$work/out" >&2; fail "the refusal does not name $rule"; }
echo "  a row that breaks a rule is refused"

echo " a database with the former names"
create former; apply former "$work/before/db"
if [ "$engine" = postgres ]; then
  customer=$schema.customer; old=$schema.issue; new=$schema.ticket; title=title; subject=subject
else
  customer="$schema.Customer"; old="$schema.Issue"; new="$schema.Ticket"; title=Title; subject=Subject
fi
if [ "$engine" = postgres ]; then c=customer_id; i=id; else c=CustomerId; i=Id; fi
a=00000000-0000-0000-0000-00000000000a
run former <<SQL
INSERT INTO $customer ($i, code, name) VALUES ('$a', 'A', 'Alpha');
INSERT INTO $old ($i, $c, $title) VALUES ('$a', '$a', 'kept');
SQL
run_pre former "$work/model/pre"
kept=$(scalar former "SELECT $subject FROM $new")
[ "$kept" = kept ] || fail "the renamed table does not hold its row: $kept"
run_pre former "$work/model/pre"
echo "  the row is kept under the new names"
echo "OK ($engine)"
