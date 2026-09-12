// Deliberately public test credentials; only use against the isolated local test server.
export async function testAccount(base) {
  const body = JSON.stringify({ username: 'protocol_check', password: 'Local-protocol-check-2026' });
  let r = await fetch(base + '/api/account/login', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body });
  if (!r.ok) r = await fetch(base + '/api/account/register', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body });
  if (!r.ok) throw new Error(await r.text());
  return r.headers.get('set-cookie').split(';')[0];
}
