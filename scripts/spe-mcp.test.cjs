'use strict';

const assert = require('node:assert/strict');
const { EventEmitter } = require('node:events');
const test = require('node:test');
const { buildChildEnvironment, main } = require('./spe-mcp.cjs');

function createLauncherHarness(platform = 'win32') {
  const systemRoot = 'C:\\Tools\\Windows';
  const parent = new EventEmitter();
  parent.stderr = { write() {} };
  const calls = [];
  const exits = [];
  const spawned = [];
  const spawnProcess = (command, args, options) => {
    const process = new EventEmitter();
    if (command === 'npx') process.pid = 4321;
    process.kill = signal => {
      calls.push(['kill', signal]);
      return true;
    };
    calls.push([command, args, options]);
    spawned.push(process);
    return process;
  };

  main({
    env: { PATH: 'path' },
    homeDir: '/home/test',
    platform,
    systemRoot,
    spawnProcess,
    processApi: parent,
    exit: code => exits.push(code)
  });

  return { calls, exits, parent, spawned, systemRoot };
}

test('Windows shutdown kills the npx process tree and waits for both processes to close', () => {
  const harness = createLauncherHarness();
  const [npx] = harness.spawned;

  harness.parent.emit('SIGTERM');

  assert.equal(harness.calls[1][0].toLowerCase(), `${harness.systemRoot}\\system32\\taskkill.exe`.toLowerCase());
  assert.deepEqual(harness.calls[1][1], ['/PID', '4321', '/T', '/F']);
  assert.deepEqual(harness.calls[1][2], { stdio: 'ignore', windowsHide: true });
  assert.equal(harness.calls.some(call => call[0] === 'kill'), false);

  harness.spawned[1].emit('close', 0);
  assert.deepEqual(harness.exits, []);
  npx.emit('exit', 0, null);
  npx.emit('close', 0, null);
  assert.deepEqual(harness.exits, [0]);
});

test('A failed Windows tree shutdown signals the owned wrapper and waits for it to close', () => {
  const harness = createLauncherHarness();
  const [npx] = harness.spawned;

  harness.parent.emit('SIGINT');
  harness.spawned[1].emit('close', 128);

  assert.deepEqual(harness.calls[2], ['kill', 'SIGINT']);
  assert.deepEqual(harness.exits, []);
  npx.emit('exit', null, 'SIGINT');
  npx.emit('close', null, 'SIGINT');
  assert.deepEqual(harness.exits, [1]);
});

test('Windows shutdown waits for tree termination when the wrapper closes first and ignores repeated signals', () => {
  const harness = createLauncherHarness();
  const [npx] = harness.spawned;

  harness.parent.emit('SIGTERM');
  harness.parent.emit('SIGINT');
  npx.emit('exit', null, 'SIGTERM');
  npx.emit('close', null, 'SIGTERM');

  assert.deepEqual(harness.exits, []);
  assert.equal(
    harness.calls.filter(call => call[0].toLowerCase() === `${harness.systemRoot}\\system32\\taskkill.exe`.toLowerCase()).length,
    1
  );
  harness.spawned[1].emit('close', 0);
  assert.deepEqual(harness.exits, [1]);
});

test('Normal child close preserves its exit code without starting tree shutdown', () => {
  const harness = createLauncherHarness();
  const [npx] = harness.spawned;

  npx.emit('exit', 7, null);
  npx.emit('close', 7, null);

  assert.deepEqual(harness.exits, [7]);
  assert.equal(harness.calls.length, 1);
});

test('Child environment omits empty and unresolved optional Azure CLI paths', () => {
  for (const value of ['', '   ', '${AZURE_CONFIG_DIR:-}', '${env:AZURE_CONFIG_DIR}']) {
    const env = buildChildEnvironment({ AZURE_CONFIG_DIR: value }, '/home/test/.spe-mcp');
    assert.equal(Object.hasOwn(env, 'AZURE_CONFIG_DIR'), false, value);
    assert.equal(env.SPE_DATA_DIR, '/home/test/.spe-mcp');
  }

  assert.equal(
    buildChildEnvironment({ AZURE_CONFIG_DIR: '/home/test/.azure' }, '/home/test/.spe-mcp').AZURE_CONFIG_DIR,
    '/home/test/.azure'
  );
});
