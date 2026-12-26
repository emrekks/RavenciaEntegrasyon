// Every EF migration comes with a <name>.Designer.cs that repeats the whole model of that day (440 kB at the end of 2026). 208 of them
// were 80 % of the C# the compiler read, in every build of Validate and of the server. EF needs only the class's two attributes to find
// and run a migration; the model copy matters for the newest ones ("migrations remove" goes back to the one before) and for the few
// migrations whose SQL is worded from it (keepModel). This empties the copies of the older ones; Up and Down are never touched.
//   node .claude/scripts/trim-migration-models.mjs           empties all but the newest 3
//   node .claude/scripts/trim-migration-models.mjs --check   exit 1 when more than 15 copies are there beside keepModel
// Proof after a change here: "dotnet ef migrations script 0 <last>" and "... <last> 0" give the same SQL before and after.
import fs from 'node:fs'
import path from 'node:path'

const folder = process.env.MIGRATIONS_DIR ?? path.resolve(import.meta.dirname, '../../src/MarketplaceHub.Infrastructure/Persistence/Migrations')
const keepNewest = 3
const limit = 15
// AlterColumn migrations that change only nullability: without the model (their own for Up, the previous one's for Down) EF adds a
// needless "ALTER COLUMN ... TYPE" with the type the column already has.
const keepModel = new Set(['20261105140159_CollapsePackageLineAllocations', '20261105161641_AllowUnknownQuestionAndReturnDates', '20261222163240_DropPushApnsCredentials', '20261223171433_MakeChannelOfferVatNullable'])

const model = /\r?\n        \/\/\/ <inheritdoc \/>\r?\n        protected override void BuildTargetModel\(ModelBuilder modelBuilder\)\r?\n        \{\r?\n#pragma warning disable[\s\S]*?\r?\n        \}\r?\n(?=    \}\r?\n\}\s*$)/
const full = fs.readdirSync(folder).filter(name => name.endsWith('.Designer.cs')).sort()
  .filter(name => !keepModel.has(name.slice(0, -'.Designer.cs'.length)) && model.test(fs.readFileSync(path.join(folder, name), 'utf8')))

if (process.argv.includes('--check')) {
  if (full.length > limit) {
    console.error(`${full.length} migrations carry a copy of the whole model (limit ${limit}), which slows every build: run node .claude/scripts/trim-migration-models.mjs and commit it.`)
    process.exit(1)
  }
  console.log(`${full.length} migrations carry a model copy (limit ${limit})`)
} else {
  const old = full.slice(0, -keepNewest)
  for (const name of old) {
    const file = path.join(folder, name)
    fs.writeFileSync(file, fs.readFileSync(file, 'utf8').replace(model, '\n'))
  }
  console.log(`${old.length} model copies emptied, the newest ${full.length - old.length} kept`)
}
