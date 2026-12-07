#!/usr/bin/env bash
# Vendors cel-spec's conformance suite for Oagents.Expressions' conformance tests (ConformanceTests.cs):
#
# - the protos that describe its test files and the messages their tests use, into cel-spec/proto, which the test project
#   compiles (cel.expr's own messages come compiled in Celly.Protobuf);
# - its test files, tests/simple/testdata/*.textproto, as binary protobuf in cel-spec/testdata/*.binpb, since protobuf's C#
#   library doesn't read the text format;
# - cel-spec's license, and VENDORED.txt, which records the commit.
#
# The commit is the one that the pinned Celly reports conforming to, CellyInfo.SpecCommit, which a test checks VENDORED.txt
# against: run this with the new commit when an update of Celly changes it. Needs git and protoc ($PROTOC, protoc on the
# PATH, or the one in Grpc.Tools' NuGet package).
set -euo pipefail

COMMIT="${1:?usage: vendor.sh <cel-spec commit>, which CellyInfo.SpecCommit gives for the pinned Celly}"
REPOSITORY="https://github.com/cel-expr/cel-spec.git"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TARGET="$HERE/cel-spec"

PROTOC="${PROTOC:-}"
if [[ -z "$PROTOC" ]] && command -v protoc > /dev/null; then
  PROTOC="$(command -v protoc)"
fi
if [[ -z "$PROTOC" ]]; then
  PACKAGES="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
  PROTOC="$(find "$PACKAGES/grpc.tools" -path '*/tools/*' -name protoc -type f 2> /dev/null | sort | tail -1)"
fi
[[ -x "$PROTOC" ]] || { echo "protoc not found: set PROTOC, or restore the tests, which bring Grpc.Tools" >&2; exit 1; }

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
git init -q "$WORK/cel-spec"
git -C "$WORK/cel-spec" fetch -q --depth 1 "$REPOSITORY" "$COMMIT"
git -C "$WORK/cel-spec" checkout -q FETCH_HEAD
SPEC="$WORK/cel-spec"

rm -rf "$TARGET"
mkdir -p "$TARGET/proto/cel/expr/conformance/test" "$TARGET/proto/cel/expr/conformance/proto2" "$TARGET/proto/cel/expr/conformance/proto3" "$TARGET/testdata"
cp "$SPEC"/proto/cel/expr/{syntax,checked,value,eval}.proto "$TARGET/proto/cel/expr/"
cp "$SPEC/proto/cel/expr/conformance/test/simple.proto" "$TARGET/proto/cel/expr/conformance/test/"
cp "$SPEC"/proto/cel/expr/conformance/proto2/{test_all_types,test_all_types_extensions}.proto "$TARGET/proto/cel/expr/conformance/proto2/"
cp "$SPEC/proto/cel/expr/conformance/proto3/test_all_types.proto" "$TARGET/proto/cel/expr/conformance/proto3/"
cp "$SPEC/LICENSE" "$TARGET/LICENSE"

count=0
for file in "$SPEC"/tests/simple/testdata/*.textproto; do
  # The messages of TestAllTypes are listed, so that protoc can encode the values that tests pack in google.protobuf.Any.
  "$PROTOC" --proto_path="$SPEC/proto" \
    --encode=cel.expr.conformance.test.SimpleTestFile \
    cel/expr/conformance/test/simple.proto \
    cel/expr/conformance/proto2/test_all_types.proto \
    cel/expr/conformance/proto2/test_all_types_extensions.proto \
    cel/expr/conformance/proto3/test_all_types.proto \
    < "$file" > "$TARGET/testdata/$(basename "$file" .textproto).binpb"
  count=$((count + 1))
done

cat > "$TARGET/VENDORED.txt" <<EOF
$REPOSITORY
$COMMIT
$count test files from tests/simple/testdata, encoded as cel.expr.conformance.test.SimpleTestFile by $("$PROTOC" --version).
Written by ../vendor.sh: run it again rather than editing these files.
EOF
echo "Vendored cel-spec $COMMIT: $count test files."
