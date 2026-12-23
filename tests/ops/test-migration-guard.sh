#!/usr/bin/env bash
# tests/ops/migration-guard.sh (VERITABANI-DAGITIM-3 and -5) against fake migration files, and against the tree.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

echo "migration guard"

# Writes a migration whose Up() body is $2 (and an optional marker comment $3) as $work/<id>_Name.cs.
migration() {
  local file="$work/$1.cs"
  cat > "$file" <<EOF
namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    public partial class Fake : Migration
    {
        ${3:-}
        protected override void Up(MigrationBuilder migrationBuilder)
        {
$2
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "Down", schema: "s", table: "t");
            migrationBuilder.CreateIndex(name: "IX_down", schema: "s", table: "t", column: "C");
        }
    }
}
EOF
}

guard() { MIGRATION_GUARD_SINCE=20990101000000 bash "$tests_dir/migration-guard.sh" "$work" 2>&1; }
expect_fail() {
  local output status=0
  output="$(guard)" || status=$?
  assert_eq "1" "$status" "$1 fails"
  assert_contains "$output" "$2" "$1 names the problem"
  rm -f -- "$work"/*.cs
}
expect_pass() {
  local output status=0
  output="$(guard)" || status=$?
  assert_eq "0" "$status" "$1 passes"
  rm -f -- "$work"/*.cs
}

migration 20990101000001_Drop '            migrationBuilder.DropColumn(name: "Old", schema: "sales", table: "orders");'
expect_fail "a dropped column" "contract: DropColumn"

migration 20990101000001_Rename '            migrationBuilder.RenameColumn(name: "A", schema: "sales", table: "orders", newName: "B");'
expect_fail "a renamed column" "contract: RenameColumn"

migration 20990101000001_NotNull '            migrationBuilder.AlterColumn<string>(name: "A", schema: "sales", table: "orders", nullable: false,
                oldClrType: typeof(string), oldNullable: true);'
expect_fail "a column made NOT NULL" "contract: AlterColumn"

migration 20990101000001_SqlDrop '            migrationBuilder.Sql("ALTER TABLE sales.orders DROP COLUMN \"Old\"");'
expect_fail "SQL that drops a column" "contract: SQL"

migration 20990101000001_SqlNotNull '            migrationBuilder.Sql("""ALTER TABLE sales.orders ALTER COLUMN "Note" SET NOT NULL""");'
expect_fail "SQL that makes a column NOT NULL" 'contract: SQL "ALTER COLUMN "Note" SET NOT NULL" on existing table orders'

migration 20990101000001_SqlNotNullSecond '            migrationBuilder.Sql(@"alter table if exists only sales.""orders""
                alter ""A"" drop default,
                alter ""B"" set not null");'
expect_fail "SET NOT NULL as a second action, without COLUMN" "contract: SQL \"alter"

migration 20990101000001_SqlNotNullPhase2 '            migrationBuilder.Sql("""ALTER TABLE sales.orders ALTER COLUMN "Note" SET NOT NULL""");' \
  '// expand-contract: phase 2 of 20990101000000_AlwaysWriteNote'
expect_pass "SET NOT NULL marked as phase 2"

migration 20990101000001_SqlNotNullNewTable '            migrationBuilder.Sql("CREATE TABLE sales.\"fresh\" (\"Id\" uuid NOT NULL, \"A\" integer)");
            migrationBuilder.Sql("ALTER TABLE sales.\"fresh\" ALTER COLUMN \"A\" SET NOT NULL");'
expect_pass "SET NOT NULL on a table the migration creates"

migration 20990101000001_SqlNullable '            migrationBuilder.Sql("""ALTER TABLE sales.orders ALTER COLUMN "Note" DROP NOT NULL""");
            migrationBuilder.Sql("""ALTER TABLE sales.orders ADD CONSTRAINT ck_note CHECK ("Note" IS NOT NULL) NOT VALID""");
            // ALTER TABLE sales.orders ALTER COLUMN "Note" SET NOT NULL follows in the next release.'
expect_pass "DROP NOT NULL, a NOT NULL check and a comment about SET NOT NULL"

migration 20990101000001_Phase2 '            migrationBuilder.DropColumn(name: "Old", schema: "sales", table: "orders");' \
  '// expand-contract: phase 2 of 20990101000000_StopReadingOld'
expect_pass "a drop marked as phase 2"

migration 20990101000001_Index '            migrationBuilder.CreateIndex(name: "IX_orders_A", schema: "sales", table: "orders", column: "A");'
expect_fail "an index on an existing table" "lock: CreateIndex on existing table orders"

migration 20990101000001_Fk '            migrationBuilder.AddForeignKey(name: "FK_a", schema: "sales", table: "orders", column: "A",
                principalSchema: "sales", principalTable: "b", principalColumn: "Id");'
expect_fail "a foreign key on an existing table" "lock: AddForeignKey"

migration 20990101000001_SqlIndex '            migrationBuilder.Sql("CREATE UNIQUE INDEX \"UX_a\" ON sales.orders (\"A\")");'
expect_fail "SQL CREATE INDEX without CONCURRENTLY" "without CONCURRENTLY"

migration 20990101000001_Concurrent '            migrationBuilder.Sql("SET lock_timeout = 0", suppressTransaction: true);
            migrationBuilder.Sql("DROP INDEX CONCURRENTLY IF EXISTS sales.\"UX_a\"", suppressTransaction: true);
            migrationBuilder.Sql("CREATE UNIQUE INDEX CONCURRENTLY \"UX_a\" ON sales.orders (\"A\") NULLS NOT DISTINCT", suppressTransaction: true);
            migrationBuilder.Sql("RESET lock_timeout", suppressTransaction: true);
            migrationBuilder.Sql("ALTER TABLE sales.orders ADD CONSTRAINT ck_a CHECK (\"A\" > 0) NOT VALID");
            migrationBuilder.Sql("ALTER TABLE sales.orders VALIDATE CONSTRAINT ck_a");'
expect_pass "the CONCURRENTLY and NOT VALID patterns"

migration 20990101000001_SuppressedLast '            migrationBuilder.AddColumn<string>(name: "Note", schema: "sales", table: "orders", nullable: true);
            migrationBuilder.Sql("SET lock_timeout = 0", suppressTransaction: true);
            migrationBuilder.Sql("CREATE INDEX CONCURRENTLY \"IX_a\" ON sales.orders (\"A\")", suppressTransaction: true);'
expect_fail "a suppressTransaction command after a transactional one" "order: suppressTransaction Sql after a transactional command"

migration 20990101000001_SuppressedLastLockOk '            migrationBuilder.AddColumn<string>(name: "Note", schema: "sales", table: "orders", nullable: true);
            migrationBuilder.Sql("CREATE INDEX CONCURRENTLY \"IX_a\" ON sales.orders (\"A\")", suppressTransaction: true);' \
  '// migration-lock-ok: the marker does not excuse the order rule'
expect_fail "the order rule with a lock marker" "order: suppressTransaction"

migration 20990101000001_SqlType '            migrationBuilder.Sql("ALTER TABLE sales.orders ALTER COLUMN \"Total\" TYPE numeric(18,4)");'
expect_fail "SQL that changes a column type" "lock: SQL \"ALTER COLUMN"

migration 20990101000001_SqlSetDataType '            migrationBuilder.Sql(@"ALTER TABLE sales.orders ALTER COLUMN ""Total"" SET DATA TYPE bigint");'
expect_fail "SQL SET DATA TYPE" "rewrites the table"

migration 20990101000001_TypeLockOk '            migrationBuilder.Sql("ALTER TABLE ops.tiny ALTER COLUMN \"Name\" TYPE character varying(512)");' \
  '// migration-lock-ok: a varchar widening needs no table rewrite'
expect_pass "a type change marked as a deliberate exception"

migration 20990101000001_SqlCheck '            migrationBuilder.Sql("ALTER TABLE sales.orders ADD CONSTRAINT ck_total CHECK (\"Total\" >= 0)");'
expect_fail "SQL ADD CONSTRAINT CHECK without NOT VALID" "lock: SQL ADD CONSTRAINT on existing table orders"

migration 20990101000001_SqlFk '            migrationBuilder.Sql("""
                ALTER TABLE ONLY "sales"."orders" ADD CONSTRAINT "FK_orders_x" FOREIGN KEY ("TenantId", "XId") REFERENCES sales.x ("TenantId", "Id")
                """, suppressTransaction: true);'
expect_fail "SQL ADD CONSTRAINT FOREIGN KEY without NOT VALID" "existing table orders"

migration 20990101000001_SqlFkNotValid '            migrationBuilder.Sql("""
                ALTER TABLE sales.orders ADD CONSTRAINT "FK_orders_x" FOREIGN KEY ("TenantId", "XId") REFERENCES sales.x ("TenantId", "Id") NOT VALID;
                """, suppressTransaction: true);
            migrationBuilder.Sql("ALTER TABLE sales.orders VALIDATE CONSTRAINT \"FK_orders_x\"", suppressTransaction: true);
            migrationBuilder.Sql("ALTER TABLE sales.orders ADD CONSTRAINT \"UX_orders_a\" UNIQUE USING INDEX \"UX_orders_a\"");'
expect_pass "SQL ADD CONSTRAINT NOT VALID (raw string) and UNIQUE USING INDEX"

migration 20990101000001_SqlNewTable '            migrationBuilder.Sql("CREATE TABLE IF NOT EXISTS sales.\"fresh\" (\"Id\" uuid NOT NULL, \"A\" integer)");
            migrationBuilder.Sql("ALTER TABLE sales.\"fresh\" ADD CONSTRAINT ck_fresh_a CHECK (\"A\" > 0)");'
expect_pass "SQL ADD CONSTRAINT on a table the migration creates"

migration 20990101000001_NewTable '            migrationBuilder.CreateTable(
                name: "fresh",
                schema: "sales",
                columns: table => new { Id = table.Column<Guid>(type: "uuid", nullable: false) });
            migrationBuilder.CreateIndex(name: "IX_fresh_A", schema: "sales", table: "fresh", column: "A");
            migrationBuilder.AddColumn<string>(name: "Note", schema: "sales", table: "orders", nullable: true);'
expect_pass "an index on a table the migration creates, and a nullable column"

# SQL outside Up(): the constants and helpers of the class that Up() uses count, those only Down() uses do not.
migration 20990101000001_ConstSql '            migrationBuilder.Sql(Forward);' \
  'private const string Forward = """ALTER TABLE sales.orders DROP COLUMN "Old";""";'
expect_fail "SQL in a constant above Up()" 'contract: SQL "DROP COLUMN"'

migration 20990101000001_HelperSql '            Apply(migrationBuilder);' \
  'private static readonly (string Name, string Sql)[] Steps =
        [
            ("IX_a", "CREATE INDEX \"IX_a\" ON sales.orders (\"A\")"),
        ];

        private static void Apply(MigrationBuilder migrationBuilder)
        {
            foreach (var (_, sql) in Steps) migrationBuilder.Sql(sql);
        }
'
expect_fail "SQL in a table a helper of Up() reads" "without CONCURRENTLY"

migration 20990101000001_HelperBelow '            Tighten(migrationBuilder);'
# The same helper below Down(), at the end of the class.
sed -i 's|^    }$|\n        private static void Tighten(MigrationBuilder migrationBuilder) =>\n            migrationBuilder.Sql("ALTER TABLE sales.orders ALTER COLUMN a SET NOT NULL");\n    }|' \
  "$work/20990101000001_HelperBelow.cs"
expect_fail "SQL in a helper below Down()" "SET NOT NULL"

migration 20990101000001_DownOnly '            migrationBuilder.AddColumn<string>(name: "Note", schema: "sales", table: "orders", nullable: true);' \
  'private const string Back = "ALTER TABLE sales.orders DROP COLUMN \"Note\"";
'
sed -i 's|migrationBuilder.DropColumn(name: "Down".*|migrationBuilder.Sql(Back);|' "$work/20990101000001_DownOnly.cs"
expect_pass "a constant only Down() uses"

migration 20990101000001_HelperConcurrent '            Build(migrationBuilder, "IX_a");' \
  '// The first release built this with a plain CREATE INDEX and a DROP TABLE.
        private static void Build(MigrationBuilder migrationBuilder, string name) =>
            migrationBuilder.Sql($"CREATE INDEX CONCURRENTLY \"{name}\" ON sales.orders (\"A\")", suppressTransaction: true);
'
expect_pass "a helper that follows the rules, and a comment above it"

migration 20990101000001_LockOk '            migrationBuilder.CreateIndex(name: "IX_tiny_A", schema: "ops", table: "tiny", column: "A");' \
  '// migration-lock-ok: ops.tiny holds a handful of rows'
expect_pass "an index marked as a deliberate exception"

migration 20980101000001_Older '            migrationBuilder.DropColumn(name: "Old", schema: "sales", table: "orders");'
expect_pass "a migration before the cutoff"

# The default cutoff covers no migration that is already on main.
status=0
output="$(bash "$tests_dir/migration-guard.sh" 2>&1)" || status=$?
assert_eq "0" "$status" "the migrations in the tree pass ($output)"

finish "migration guard"
