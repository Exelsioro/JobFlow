// node watch-workflow.cjs <SQLite database> <workflow run ID> <output.ndjson>
// Read-only observer; restart with the same arguments after a reboot to append samples.
const fs = require('node:fs');
const os = require('node:os');
const { DatabaseSync } = require('node:sqlite');
const [databasePath, runId, output] = process.argv.slice(2);
if (!databasePath || !runId || !output) throw Error('Expected database path, workflow run ID and output path.');
const db = new DatabaseSync(databasePath, { readOnly: true, timeout: 3000 });
const query = db.prepare('SELECT Status,Stage,Checked,Prepared,Rejected,Skipped,Errors,NeedsAttention,Submitted FROM WorkflowRun WHERE Id=?');
const id = runId.toUpperCase();
if (!query.get(id)) throw Error('Workflow run not found.');
function sample() {
    const snapshot = { utc: new Date().toISOString(), runId, availableMiB: Math.round(os.freemem() / 1048576),
        totalMiB: Math.round(os.totalmem() / 1048576) };
    try { snapshot.run = query.get(id); } catch (error) { snapshot.readError = error.message; }
    const line = JSON.stringify(snapshot);
    fs.appendFileSync(output, line + '\n');
    console.log(line);
    if (snapshot.run && snapshot.run.Status !== 'Running') db.close();
    else setTimeout(sample, 45000);
}
sample();
