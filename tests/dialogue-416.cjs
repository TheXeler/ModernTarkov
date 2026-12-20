// Run against the isolated, running SPT 4.1.6 server. No profile is required.
const assert = require('node:assert/strict')
const https = require('node:https')
const { inflateSync } = require('node:zlib')

function read(version, token) {
  const headers = { 'Content-Type': 'application/json', 'Content-Length': 2,
    requestcompressed: '0', 'X-ModernTarkov-Dialogue-Version': token }
  if (version) headers['X-ModernTarkov-Version'] = version
  return new Promise((resolve, reject) => {
    const req = https.request({ hostname: '127.0.0.1', port: 6969, method: 'POST',
      path: '/client/dialogue', headers, rejectUnauthorized: false }, res => {
      const chunks = []
      res.on('error', reject)
      res.on('data', chunk => chunks.push(chunk))
      res.on('end', () => {
        try {
          assert.equal(res.statusCode, 200)
          const bytes = Buffer.concat(chunks)
          const body = JSON.parse(inflateSync(bytes))
          assert.equal(body.err, 0)
          console.log(version || 'no version', bytes.length)
          resolve(body.data)
        } catch (error) { reject(error) }
      })
    })
    req.setTimeout(8000, () => req.destroy(new Error('dialogue timeout')))
    req.on('error', reject)
    req.end('{}')
  })
}

async function verify() {
  const cold = await read('40743.1.13', '1')
  const token = cold.modernTarkovDialogueVersion
  assert.match(token, /^[0-9A-F]{64}$/)
  assert.ok(cold.templates.elements.length)
  assert.deepEqual(await read('40743.1.12', token), { modernTarkovDialogueVersion: token, unchanged: true })
  for (const version of ['40087.1.13', '40743.2.13', null]) {
    const original = await read(version, token)
    assert.ok(require('node:util').isDeepStrictEqual(original, cold.templates), 'template mismatch')
  }
  console.log('Dialogue content, cache hit and fallback checks passed.')
}
verify().catch(error => { console.error(error); process.exitCode = 1 })
