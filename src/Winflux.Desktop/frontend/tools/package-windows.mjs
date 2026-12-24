import { createHash } from 'node:crypto'
import {
  copyFileSync, existsSync, lstatSync, mkdirSync, mkdtempSync, readFileSync,
  readdirSync, renameSync, rmSync, writeFileSync,
} from 'node:fs'
import { createRequire } from 'node:module'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { build, release } from './version.mjs'

const base = fileURLToPath(new URL('../', import.meta.url))
const require = createRequire(import.meta.url)
const { productName, name, devDependencies } = require('../package.json')
const executable = 'Winflux.UI.exe'
const icon = join(base, '../brand/Winflux.ico')
const runtime = dirname(require('electron'))
const dist = join(base, 'dist')
const out = join(base, 'dist-installed')
const runtimeDigest = '6c5e608d5ad6aabc47d95d1ff1769187f511c8d25a3c825ea8c06f47a2063391'
const source = 'c7d225b489ce1156337658b596fedee5a3d6beba'
const runtimeFiles = [
  'chrome_100_percent.pak', 'chrome_200_percent.pak', 'd3dcompiler_47.dll', 'dxcompiler.dll',
  'electron_wer.dll', 'ffmpeg.dll', 'icudtl.dat', 'LICENSE', 'LICENSES.chromium.html',
  'resources.pak', 'snapshot_blob.bin', 'v8_context_snapshot.bin', 'version',
  'vk_swiftshader_icd.json', 'vk_swiftshader.dll', 'vulkan-1.dll',
]
const modules = ['main', 'window', 'preload', 'protocol', 'migrate']

function copy(file, target) {
  if (!lstatSync(file).isFile()) throw Error('Expected a regular file: ' + file)
  mkdirSync(dirname(target), { recursive: true })
  copyFileSync(file, target)
}

function windowsExecutable() {
  const { NtExecutable, NtExecutableResource, Data, Resource } = require('resedit')
  const bytes = readFileSync(join(runtime, 'electron.exe'))
  if (createHash('sha256').update(bytes).digest('hex') !== runtimeDigest)
    throw Error('Unexpected Electron executable. Verify the source zip and re-review runtime files.')
  const parts = [...release.split('-')[0].split('.').map(Number), 0]
  if (parts.length !== 4 || parts.some(v => !Number.isInteger(v) || v < 0 || v > 65535))
    throw Error('Invalid Winflux file version')
  const exe = NtExecutable.from(bytes)
  const resources = NtExecutableResource.from(exe)
  const icons = Data.IconFile.from(readFileSync(icon)).icons.map(item => item.data)
  const groups = Resource.IconGroupEntry.fromEntries(resources.entries)
  const versions = Resource.VersionInfo.fromEntries(resources.entries)
  if (groups.length !== 1 || versions.length !== 1 || !icons.length)
    throw Error('Unexpected Electron executable resources')
  Resource.IconGroupEntry.replaceIconsForResource(resources.entries, groups[0].id, groups[0].lang, icons)
  const info = versions[0]
  const locales = info.getAllLanguagesForStringValues()
  if (!locales.length) throw Error('No Electron version information')
  for (const locale of locales) {
    info.setFileVersion(...parts, locale.lang)
    info.setProductVersion(...parts, locale.lang)
    info.removeStringValue(locale, 'CompanyName')
    info.removeStringValue(locale, 'LegalCopyright')
    info.setStringValues(locale, {
      ProductName: productName, FileDescription: productName,
      FileVersion: release, ProductVersion: release, InternalName: 'Winflux.UI', OriginalFilename: executable,
    })
  }
  info.outputToResourceEntries(resources.entries)
  resources.outputResource(exe)
  return Buffer.from(exe.generate())
}

function renderer(app, stage) {
  const target = join(app, 'dist')
  copy(join(dist, 'index.html'), join(target, 'index.html'))
  copy(join(dist, 'marks/tide.svg'), join(target, 'marks/tide.svg'))
  let scripts = ''
  for (const file of readdirSync(join(dist, 'assets'))) {
    if (!/^[A-Za-z0-9_-]+\.(js|css)$/.test(file)) throw Error('Unexpected renderer asset ' + file)
    const asset = join(dist, 'assets', file)
    copy(asset, join(target, 'assets', file))
    if (file.endsWith('.js')) scripts += readFileSync(asset, 'utf8')
  }
  if (!scripts.includes(build) || !scripts.includes('Winflux ' + release) ||
      /Winflux Lab|winflux\.lab\.|window\.simulation|模拟数据|winflux\.test|chrome\.webview/.test(scripts))
    throw Error('Check Winflux release metadata and renderer input')
  const licenses = readFileSync(join(dist, 'THIRD-PARTY.md'), 'utf8')
  for (const section of ['@astryxdesign/core', '@stylexjs/stylex', '@serein/ui', 'react-dom', 'lucide-react', 'motion-dom']) {
    if (!licenses.includes('## ' + section + ' - ')) throw Error('Missing license for ' + section)
  }
  for (const file of ['SEREIN-LICENSE.md', 'SEREIN-TRADEMARKS.md', 'SEREIN-THIRD-PARTY.md'])
    copy(join(base, 'vendor', file), join(stage, file))
  const notice = [
    '# Winflux ' + release + ' · Windows x64',
    '',
    'Electron ' + devDependencies.electron + ' and Chromium notices are in LICENSE and LICENSES.chromium.html.',
    'The Windows executable uses the Winflux icon and version resources.',
    '',
    'Serein 1.0.1 including @serein/electron is distributed under Apache-2.0.',
    'Source https://github.com/Leon0555/Serein/tree/' + source,
    'Winflux independently adapts the desktop host and preload for its own IPC, lifecycle,',
    'first-paint gate and native caption clipping. The geometry and shadow modules are unchanged.',
    'See SEREIN-LICENSE.md, SEREIN-TRADEMARKS.md and SEREIN-THIRD-PARTY.md.',
    '',
  ].join('\n')
  writeFileSync(join(stage, 'THIRD-PARTY.md'), notice + '\n' + licenses)
}

function assemble(stage) {
  if (process.platform !== 'win32' || process.arch !== 'x64' ||
      readFileSync(join(runtime, 'version'), 'utf8').trim() !== devDependencies.electron)
    throw Error('Expected pinned Electron for Windows x64')
  for (const file of runtimeFiles) copy(join(runtime, file), join(stage, file))
  // Winflux ships in Simplified Chinese. Keep Chromium's US English fallback as well.
  for (const file of ['zh-CN.pak', 'en-US.pak']) {
    copy(join(runtime, 'locales', file), join(stage, 'locales', file))
  }

  const app = join(stage, 'resources', 'app')
  renderer(app, stage)
  const scripts = join(app, 'electron')
  for (const id of modules) copy(join(base, 'electron', id + '.cjs'), join(scripts, id + '.cjs'))
  const host = dirname(require.resolve('@serein/electron'))
  const pkg = JSON.parse(readFileSync(join(host, '..', 'package.json'), 'utf8'))
  if (pkg.version !== '1.0.1' || pkg.license !== 'Apache-2.0') throw Error('Check @serein/electron')
  for (const id of ['geometry', 'shadow']) copy(require.resolve('@serein/electron/' + id), join(scripts, id + '.cjs'))
  copy(icon, join(app, 'Winflux.ico'))
  writeFileSync(join(app, 'package.json'), JSON.stringify({
    name, productName, version: release, build, private: true, main: 'electron/main.cjs',
  }, null, 2) + '\n')
  writeFileSync(join(stage, executable), windowsExecutable())
}

// Build in a private directory. Failed validation must not replace a usable UI.
mkdirSync(join(base, '.tmp'), { recursive: true })
const scratch = mkdtempSync(join(base, '.tmp/windows-'))
const stage = join(scratch, 'app')
const previous = join(scratch, 'old')
try {
  assemble(stage)
  if (existsSync(out)) {
    if (!lstatSync(out).isDirectory() ||
        (!existsSync(join(out, executable)) && !existsSync(join(out, 'index.html')) && readdirSync(out).length))
      throw Error('Unexpected dist-installed directory')
    renameSync(out, previous)
  }
  try {
    renameSync(stage, out)
  } catch (error) {
    if (existsSync(previous)) renameSync(previous, out)
    throw error
  }
  console.log('Winflux ' + release + ' (' + build + ') · ' + join(out, executable))
} finally {
  if (!existsSync(previous) || existsSync(join(out, executable)))
    rmSync(scratch, { recursive: true, force: true })
}
