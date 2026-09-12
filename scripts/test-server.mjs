import { spawn } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const child = spawn('dotnet', ['run', '--project', 'server/BotBattles.Server/BotBattles.Server.csproj', '--no-build', '--no-launch-profile', '--', '--urls', 'http://127.0.0.1:5081'], {
  cwd: root, stdio: 'inherit', windowsHide: true,
  env: { ...process.env, BB_DATABASE_PATH: path.join(root, 'data/integration-platform.db'), Logging__LogLevel__Default: 'Warning' },
});
console.log('Isolated test server: http://127.0.0.1:5081 · data/integration-platform.db');
process.on('SIGINT', () => child.kill()); process.on('SIGTERM', () => child.kill());
child.on('exit', code => { process.exitCode = code ?? 0; });
