#!/usr/bin/env node
'use strict';

// Starts the pinned, read-only SharePoint Embedded MCP server for the clients
// that share .mcp.json (Claude Code and GitHub Copilot CLI), giving each client
// its own state directory so sign-in and tenant state never mix. The directory
// names differ from the upstream ContextRelay repository's for the same reason.

const { spawn } = require('node:child_process');
const os = require('node:os');
const path = require('node:path');

const SPE_MCP_PACKAGE = '@microsoft/spe-mcp@0.2.0-alpha.4';
const SPE_MCP_ARGS = ['start', '--read-only', '--tools', 'readOnly'];
const UNRESOLVED_ENVIRONMENT_VALUE = /^\$\{(?:env:)?[A-Z_][A-Z0-9_]*(?::-[^{}]*)?\}$/i;

/**
 * Claude Code sets CLAUDE_PROJECT_DIR for every MCP server it starts. Copilot
 * CLI passes only PATH and the variables configured in .mcp.json, so the
 * variable is absent there.
 */
function resolveClient(env) {
  return env.CLAUDE_PROJECT_DIR ? 'claude-code' : 'copilot-cli';
}

function resolveStateDir(client, homeDir) {
  return path.join(homeDir, '.spe-mcp', `contextrelayvs-${client}`);
}

function buildChildEnvironment(env, stateDir) {
  const childEnv = { ...env, SPE_DATA_DIR: stateDir };
  const azureConfigDir = childEnv.AZURE_CONFIG_DIR;
  if (typeof azureConfigDir !== 'string' || azureConfigDir.trim() === '' || UNRESOLVED_ENVIRONMENT_VALUE.test(azureConfigDir.trim())) {
    delete childEnv.AZURE_CONFIG_DIR;
  }

  return childEnv;
}

function main(options = {}) {
  const env = options.env ?? process.env;
  const client = resolveClient(env);
  const stateDir = resolveStateDir(client, options.homeDir ?? os.homedir());
  const currentPlatform = options.platform ?? process.platform;
  const spawnProcess = options.spawnProcess ?? spawn;
  const processApi = options.processApi ?? process;
  const exitProcess = options.exit ?? (code => process.exit(code));
  // stdout carries the MCP protocol, so diagnostics go to stderr.
  processApi.stderr.write(`spe-mcp launcher: client=${client} SPE_DATA_DIR=${stateDir}\n`);

  let child;
  try {
    child = spawnProcess('npx', ['--yes', SPE_MCP_PACKAGE, ...SPE_MCP_ARGS], {
      env: buildChildEnvironment(env, stateDir),
      stdio: 'inherit',
      // npx is a .cmd shim on Windows; arguments are fixed and contain no user input.
      shell: currentPlatform === 'win32'
    });
  } catch (err) {
    processApi.stderr.write(`spe-mcp launcher: failed to start npx: ${err.message}\n`);
    exitProcess(1);
    return null;
  }

  let childExited = false;
  let childClosed = false;
  let childExitCode;
  let shutdownStarted = false;
  let shutdownClosed = true;
  let finalized = false;

  const finish = () => {
    if (finalized || !childClosed || !shutdownClosed) return;
    finalized = true;
    exitProcess(childExitCode ?? 1);
  };

  const sendSignalToChild = signal => {
    try {
      child.kill(signal);
    } catch (err) {
      processApi.stderr.write(`spe-mcp launcher: failed to signal npx: ${err.message}\n`);
    }
  };

  const stop = signal => {
    if (shutdownStarted || childExited || childClosed) return;
    shutdownStarted = true;

    if (currentPlatform !== 'win32') {
      sendSignalToChild(signal);
      return;
    }

    if (!Number.isSafeInteger(child.pid) || child.pid <= 0) {
      processApi.stderr.write('spe-mcp launcher: npx has no valid process ID for tree shutdown.\n');
      sendSignalToChild(signal);
      return;
    }

    let taskkill;
    try {
      shutdownClosed = false;
      const systemRoot = options.systemRoot ?? process.env.SystemRoot ?? 'C:\\Windows';
      const taskkillPath = path.win32.join(systemRoot, 'System32', 'taskkill.exe');
      taskkill = spawnProcess(taskkillPath, ['/PID', String(child.pid), '/T', '/F'], {
        stdio: 'ignore',
        windowsHide: true
      });
    } catch (err) {
      shutdownClosed = true;
      processApi.stderr.write(`spe-mcp launcher: failed to stop the npx process tree: ${err.message}\n`);
      sendSignalToChild(signal);
      finish();
      return;
    }

    let taskkillClosed = false;
    const fallbackToWrapper = message => {
      if (taskkillClosed) return;
      taskkillClosed = true;
      shutdownClosed = true;
      processApi.stderr.write(`${message}\n`);
      sendSignalToChild(signal);
      finish();
    };

    taskkill.once('error', err => {
      fallbackToWrapper(`spe-mcp launcher: failed to stop the npx process tree: ${err.message}`);
    });
    taskkill.once('close', code => {
      if (taskkillClosed) return;
      taskkillClosed = true;
      shutdownClosed = true;
      if (code !== 0 && !childClosed) {
        processApi.stderr.write(`spe-mcp launcher: taskkill exited with code ${code}; signaling npx wrapper.\n`);
        sendSignalToChild(signal);
      }
      finish();
    });
  };

  for (const signal of ['SIGINT', 'SIGTERM']) {
    processApi.on(signal, () => stop(signal));
  }
  child.on('error', err => {
    childExitCode = 1;
    processApi.stderr.write(`spe-mcp launcher: failed to start npx: ${err.message}\n`);
  });
  child.on('exit', code => {
    childExited = true;
    childExitCode = code ?? 1;
  });
  child.on('close', (code, signal) => {
    childClosed = true;
    childExitCode ??= code ?? (signal ? 1 : 0);
    finish();
  });

  return child;
}

if (require.main === module) {
  main();
}

module.exports = { SPE_MCP_ARGS, SPE_MCP_PACKAGE, buildChildEnvironment, main, resolveClient, resolveStateDir };
