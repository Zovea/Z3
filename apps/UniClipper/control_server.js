// Loopback HTTP surface for agents driving the running app; routes and rules are in README "Agent control".
const http = require('node:http');

function startControlServer(port, handle, log) {
    const hosts = new Set([`127.0.0.1:${port}`, `localhost:${port}`]);
    const server = http.createServer((req, res) => {
        const send = (status, body) => {
            res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8' });
            res.end(JSON.stringify(body));
        };
        if (req.headers.origin !== undefined || !hosts.has(req.headers.host)) return send(403, { ok: false, error: 'loopback callers without an Origin header only' });
        if (req.method === 'POST' && !/^application\/json\b/i.test(req.headers['content-type'] || '')) return send(415, { ok: false, error: 'POST needs Content-Type: application/json' });
        const route = `${req.method} ${new URL(req.url, 'http://127.0.0.1').pathname}`;
        let body = '';
        req.setEncoding('utf8');
        req.on('data', chunk => { body += chunk; if (body.length > 65536) req.destroy(); });
        req.on('end', async () => {
            try {
                send(200, { ok: true, ...(await handle(route, body ? JSON.parse(body) : {})) });
            } catch (error) {
                send(error.status || (error instanceof SyntaxError ? 400 : 500), { ok: false, error: error.message });
            }
        });
    });
    server.on('error', error => log('WARN', 'control-server-unavailable', { port, error: error.message }));
    server.listen(port, '127.0.0.1', () => log('INFO', 'control-server-listening', { port }));
    return server;
}

module.exports = { startControlServer };
