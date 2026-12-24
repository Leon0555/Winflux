// Rebuild only from the public Apache-2.0 Git objects. Never read a working tree
// or a pre-existing archive with the same upstream version.
import { execFileSync } from 'node:child_process'
import { copyFileSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const base = fileURLToPath(new URL('../', import.meta.url))
const source = resolve(process.argv[2] || join(base, '../../../../../Serein'))
const commit = 'c7d225b489ce1156337658b596fedee5a3d6beba'
const version = '1.0.1'
const vendor = join(base, 'vendor')
const git = (...args) => execFileSync('git', ['-C', source, ...args])
const read = name => git('cat-file', 'blob', commit + ':' + name)
if (!process.env.npm_execpath || !process.env.npm_config_user_agent?.startsWith('pnpm/11.25.0 '))
  throw Error('Use pnpm 11.25.0 run vendor:serein <path-to-Serein>')
mkdirSync(vendor, { recursive: true })
mkdirSync(join(base, '.tmp'), { recursive: true })
const scratch = mkdtempSync(join(base, '.tmp/serein-'))
try {
  writeFileSync(join(scratch, 'pnpm-workspace.yaml'), "packages:\n  - '.'\n")
  for (const file of ['LICENSE.md', 'THIRD-PARTY.md', 'TRADEMARKS.md']) {
    writeFileSync(join(vendor, 'SEREIN-' + file), read(file))
  }
  for (const id of ['tokens', 'motion', 'ui', 'layouts', 'electron']) {
    const prefix = 'packages/' + id + '/'
    const dir = join(scratch, id)
    const pkg = JSON.parse(read(prefix + 'package.json'))
    if (pkg.name !== '@serein/' + id || pkg.version !== version || pkg.license !== 'Apache-2.0')
      throw Error('Check Serein identity and license')
    const files = git('ls-tree', '-r', '--name-only', commit, '--', prefix + 'src').toString().trim().split('\n')
    for (const file of files) {
      const dest = join(dir, file.slice(prefix.length))
      mkdirSync(dirname(dest), { recursive: true })
      writeFileSync(dest, read(file))
    }
    // As in a workspace release, make local references regular locked versions.
    for (const key in pkg.dependencies) {
      if (pkg.dependencies[key] === 'workspace:*') pkg.dependencies[key] = version
    }
    writeFileSync(join(dir, 'package.json'), JSON.stringify(pkg, null, 2) + '\n')
    copyFileSync(join(vendor, 'SEREIN-LICENSE.md'), join(dir, 'LICENSE.md'))
    const out = join(vendor, 'serein-' + id + '-' + version + '-' + commit.slice(0, 7) + '.tgz')
    execFileSync(process.execPath, [process.env.npm_execpath, 'pack', '--out', out], { cwd: dir, stdio: 'inherit' })
  }
} finally {
  rmSync(scratch, { recursive: true, force: true })
}
