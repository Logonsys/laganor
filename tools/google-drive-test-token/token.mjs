import { createHash, randomBytes } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { dirname, join } from 'node:path';

const [clientFile, chosenOutput] = process.argv.slice(2);
if (clientFile === undefined) {
  console.error('usage: node tools/google-drive-test-token/token.mjs <oauth-client.json> [output.json]');
  process.exit(2);
}
const outputFile = chosenOutput ?? join(dirname(clientFile), 'drive-test-token.json');

const port = 8482;
const callbackPath = '/api/v1/storage/google-drive/callback';
const redirectUri = ['http:', '', `localhost:${port}${callbackPath}`].join('/');
const authorizationUri = ['https:', '', 'accounts.google.com', 'o', 'oauth2', 'v2', 'auth'].join('/');
const tokenUri = ['https:', '', 'oauth2.googleapis.com', 'token'].join('/');
const scope = ['https:', '', 'www.googleapis.com', 'auth', 'drive.file'].join('/');

const parsed = JSON.parse(readFileSync(clientFile, 'utf8'));
const client = parsed.web ?? parsed.installed;
if (client === undefined || typeof client.client_id !== 'string' || typeof client.client_secret !== 'string') {
  console.error('The file is not an OAuth client file downloaded from the Google Cloud console.');
  process.exit(2);
}

const encode = (buffer) => buffer.toString('base64').replaceAll('+', '-').replaceAll('/', '_').replaceAll('=', '');
const state = encode(randomBytes(24));
const verifier = encode(randomBytes(48));
const challenge = encode(createHash('sha256').update(verifier).digest());
const query = new URLSearchParams({
  client_id: client.client_id,
  redirect_uri: redirectUri,
  response_type: 'code',
  scope,
  access_type: 'offline',
  prompt: 'consent',
  state,
  code_challenge: challenge,
  code_challenge_method: 'S256'
});

const server = createServer(async (request, response) => {
  const url = new URL(request.url ?? '/', redirectUri);
  if (url.pathname !== callbackPath) {
    response.writeHead(404).end();
    return;
  }
  const finish = (status, text, code) => {
    response.writeHead(status, { 'Content-Type': 'text/plain; charset=utf-8' }).end(text);
    server.close();
    console.log(text);
    process.exitCode = code;
  };
  if (url.searchParams.get('state') !== state) {
    finish(400, 'The answer does not belong to this sign-in. Run the tool again.', 1);
    return;
  }
  const code = url.searchParams.get('code');
  if (code === null) {
    finish(400, `Google did not grant access: ${url.searchParams.get('error') ?? 'unknown reason'}.`, 1);
    return;
  }
  const answer = await fetch(tokenUri, {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
    body: new URLSearchParams({
      grant_type: 'authorization_code',
      code,
      redirect_uri: redirectUri,
      client_id: client.client_id,
      client_secret: client.client_secret,
      code_verifier: verifier
    })
  });
  const body = await answer.json();
  if (!answer.ok || typeof body.refresh_token !== 'string') {
    finish(400, `Google refused the code: ${body.error ?? answer.status}.`, 1);
    return;
  }
  writeFileSync(outputFile, JSON.stringify({ client_id: client.client_id, client_secret: client.client_secret, refresh_token: body.refresh_token }), { mode: 0o600 });
  finish(200, `Saved the test token to ${outputFile}. You can close this tab.`, 0);
});

server.listen(port, '127.0.0.1', () => {
  console.log('Open this address in the browser and sign in with the Google test account:');
  console.log(`${authorizationUri}?${query.toString()}`);
});
