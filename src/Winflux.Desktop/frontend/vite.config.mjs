import {defineConfig} from 'vite'
import {readFileSync} from 'node:fs'
import {fileURLToPath} from 'node:url'

const version=readFileSync(new URL('../../../integration/Winflux.Setup/Version.txt',import.meta.url),'utf8').trim()
const release=readFileSync(new URL('../../../integration/Winflux.Setup/Release.txt',import.meta.url),'utf8').trim()
if(!/^\d{4}\.\d{2}\.\d{2}\.\d+$/.test(version))throw Error('Invalid Winflux version')
if(!/^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(-rc\.(0|[1-9]\d*))?$/.test(release))throw Error('Invalid Winflux release')

export default defineConfig(({mode})=>({
  resolve: {
    alias: {
      '#startup-data': fileURLToPath(new URL(
        mode === 'installed' ? './src/InstalledData.ts' : '../../../tests/Winflux.Desktop/Preview/fixtures.ts',
        import.meta.url
      ))
    }
  },
  define:{
    'import.meta.env.WINFLUX_LABEL':JSON.stringify('构建号 '+version),
    'import.meta.env.WINFLUX_RELEASE':JSON.stringify('Winflux '+release)
  },
  build:{license:mode==='installed'?{fileName:'frontend-licenses.md'}:false}
}))
