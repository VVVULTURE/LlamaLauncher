// A minimal MCP server over streamable HTTP. It records the Authorization header of every request
// to a log file, so a test can prove which credential an AI tool actually sent.
// usage: node fake-http-mcp.mjs <port> <logfile>
import http from 'node:http';
import fs from 'node:fs';

const port = Number(process.argv[2]);
const logFile = process.argv[3];

const server = http.createServer((req, res) => {
  let body = '';
  req.on('data', c => (body += c));
  req.on('end', () => {
    fs.appendFileSync(logFile, JSON.stringify({ method: req.method, auth: req.headers['authorization'] ?? null }) + '\n');
    if (req.method !== 'POST') { res.writeHead(405).end(); return; }
    let msg; try { msg = JSON.parse(body); } catch { res.writeHead(400).end(); return; }
    if (msg.id === undefined) { res.writeHead(202).end(); return; }
    let result = {};
    if (msg.method === 'initialize')
      result = { protocolVersion: msg.params?.protocolVersion ?? '2025-03-26', capabilities: { tools: {} }, serverInfo: { name: 'fake-github', version: '1.0.0' } };
    else if (msg.method === 'tools/list') result = { tools: [] };
    res.writeHead(200, { 'content-type': 'application/json' });
    res.end(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result }));
  });
});
server.listen(port, '127.0.0.1');
