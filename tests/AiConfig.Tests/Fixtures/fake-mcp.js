// Minimalni stdio MCP strežnik za teste: initialize + tools/list z dvema stranema.
// FAKE_MODE=crash → takoj konča; FAKE_MODE=error → initialize vrne JSON-RPC napako.
const readline = require('node:readline');
const mode = process.env.FAKE_MODE || '';
if (mode === 'crash') { process.stderr.write('fake crash\n'); process.exit(3); }

process.stdout.write('to ni JSON in ga mora tester ignorirati\n');
process.stderr.write('fake-mcp zagnan\n');

const send = (o) => process.stdout.write(JSON.stringify(o) + '\n');
readline.createInterface({ input: process.stdin }).on('line', (line) => {
  const msg = JSON.parse(line);
  if (msg.id === undefined) return; // notifikacija
  if (msg.method === 'initialize') {
    if (mode === 'error') return send({ jsonrpc: '2.0', id: msg.id, error: { code: -32000, message: 'zavrnjeno' } });
    return send({ jsonrpc: '2.0', id: msg.id, result: {
      protocolVersion: msg.params.protocolVersion,
      capabilities: { tools: {} },
      serverInfo: { name: 'fake-mcp', version: '1.2.3' },
    } });
  }
  if (msg.method === 'tools/list') {
    const page2 = msg.params && msg.params.cursor === 'p2';
    return send({ jsonrpc: '2.0', id: msg.id, result: page2
      ? { tools: [{ name: 'tretje', inputSchema: { type: 'object' } }] }
      : { tools: [{ name: 'prvo', inputSchema: { type: 'object' } }, { name: 'drugo', inputSchema: { type: 'object' } }], nextCursor: 'p2' } });
  }
  send({ jsonrpc: '2.0', id: msg.id, error: { code: -32601, message: 'neznana metoda' } });
});
