## [1.2.0-rc.1](https://github.com/pksorensen/pks-cli/compare/v1.1.0...v1.2.0-rc.1) (2025-12-26)


### 🚀 Features

* add commit-analyzer and release-notes-generator to semantic-release installation ([32a591d](https://github.com/pksorensen/pks-cli/commit/32a591d9b8b4d6a080670865e18f3a47f84ed8db))
* Add devcontainer spawning functionality and related services ([16f9905](https://github.com/pksorensen/pks-cli/commit/16f9905846dc8b095a5e569ca2b65124de450c63))
* add initializeCommand to set up environment variables in devcontainer templates ([4d20fc4](https://github.com/pksorensen/pks-cli/commit/4d20fc4f35b9e4dbba3594a6ad571eb7900aa995))
* Add PKS Fullstack DevContainer template with comprehensive setup ([5c4bf23](https://github.com/pksorensen/pks-cli/commit/5c4bf23abd95aa83f35c797192ecc7f3dc43bb0f))
* add semantic release configuration for multiple templates ([2389ff8](https://github.com/pksorensen/pks-cli/commit/2389ff8d2cf19b4740f8366f407b38fab240ec2e))
* Enhance command execution with working directory support and Windows compatibility ([1634ea8](https://github.com/pksorensen/pks-cli/commit/1634ea896c5b185cba9fa3bf69428e295c3b09d0))
* Enhance devcontainer CLI detection with multiple approaches ([ae80a9d](https://github.com/pksorensen/pks-cli/commit/ae80a9d11f5f37db7bd10d6abc9a83a248104d42))
* Enhance semantic release process with detailed release summary generation ([78103d3](https://github.com/pksorensen/pks-cli/commit/78103d3d18b0feae7ed8d521aae424fd170c0962))
* Implement bootstrap container strategy for cross-platform devcontainer support ([f072597](https://github.com/pksorensen/pks-cli/commit/f072597f0eeed59cd201b7803a9b401fe656ea89))
* refactored things ([a068996](https://github.com/pksorensen/pks-cli/commit/a068996ee53e95eaad61576ecf0d97dc1cd9d050))
* upgrade to .NET 10 and update related configurations ([179435b](https://github.com/pksorensen/pks-cli/commit/179435b888d38cc9aac7a53011503280e8faacf1))


### 🐛 Bug Fixes

* added updated devcontainer ([ca13552](https://github.com/pksorensen/pks-cli/commit/ca135528d7f7f8af28f5d3284f9710a0b1e119c4))
* clean up bloated CHANGELOG entries ([43f2854](https://github.com/pksorensen/pks-cli/commit/43f285405b9641082eb2ee33855648b5801bf664))
* CLI workflow should only use CLI tags (v*), not template tags ([cc8d9c6](https://github.com/pksorensen/pks-cli/commit/cc8d9c6b195c4e3a928b5ea86dc8765e35e672d8))
* convert semver to numeric format for AssemblyVersion ([8e23f1b](https://github.com/pksorensen/pks-cli/commit/8e23f1b4a50e46d7b7d09939ca64e36d490dcfec))
* Correct resource path for embedded Dockerfile in DevcontainerSpawnerService ([69fac98](https://github.com/pksorensen/pks-cli/commit/69fac987c9eb782c89225fad6a5d97a3fe276ba2))
* Correct version parsing in template discovery to use NuGetVersion ([6ce4e17](https://github.com/pksorensen/pks-cli/commit/6ce4e17848abf0cff71fa03443f8eefc5e689d7b))
* display .NET runtime version in welcome banner ([1a554f6](https://github.com/pksorensen/pks-cli/commit/1a554f6a969ace1b3809617f4b497b3b295b9c2b))
* embed version in assemblies during pack by rebuilding with version properties ([ae25c7a](https://github.com/pksorensen/pks-cli/commit/ae25c7a04d1baba64eeb36681225d5232c1b19f1))
* ensure correct path for semantic-release config file in release workflows ([3ccec4a](https://github.com/pksorensen/pks-cli/commit/3ccec4a5d04c52232bd36acbf5664fdf613848e6))
* Escape markup in error and warning messages for better display ([9e75df1](https://github.com/pksorensen/pks-cli/commit/9e75df1871d2f6427ae45a724f1a9b985e468844))
* fetch tags in checkout to allow semantic-release to find previous releases ([c3f15e7](https://github.com/pksorensen/pks-cli/commit/c3f15e7a1a9228f7f042665497f4fa1eaf9009d5))
* hide chore commits from release notes to prevent bloated messages ([d0be154](https://github.com/pksorensen/pks-cli/commit/d0be154ccdc25b201f30fc9c72cd5e694bac5d11))
* Include .env template files in all template packages ([d793177](https://github.com/pksorensen/pks-cli/commit/d793177003cee03ad4d79dd38e9c134069647b21))
* install semantic-release plugins locally instead of globally ([d7160f1](https://github.com/pksorensen/pks-cli/commit/d7160f1b58a21ddf7fded21052c90f376748d2ba))
* refine template change detection logic in semantic release workflow ([33b0c81](https://github.com/pksorensen/pks-cli/commit/33b0c810583d00151e3cb78328abc30632d8e876))
* remove old monolithic semantic-release config to avoid confusion ([5d203ce](https://github.com/pksorensen/pks-cli/commit/5d203cee1b19608581aca5cc7976d118824a33cf))
* remove successCmd that was aborting pre-release creation ([5b800a2](https://github.com/pksorensen/pks-cli/commit/5b800a2b8cdca32c9bf6ca574136c078e09a4a58))
* streamline .NET workflow by removing unnecessary working-directory specifications ([ce1194e](https://github.com/pksorensen/pks-cli/commit/ce1194e21c8fc81376d24dd0af2ffd3479277be8))

# Changelog - PKS CLI

All notable changes to the PKS CLI tool will be documented in this file.

The CLI follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html) and uses [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/).

For template-specific changes, see their respective CHANGELOG files:
- [DevContainer Template](../templates/devcontainer/CHANGELOG.md)
- [Claude .NET 9 Template](../templates/claude-dotnet-9/CHANGELOG.md)
- [Claude .NET 10 Full Template](../templates/claude-dotnet-10-full/CHANGELOG.md)
- [PKS Fullstack Template](../templates/pks-fullstack/CHANGELOG.md)

## [7.59.0](https://github.com/pksorensen/pks-cli/compare/v7.58.0...v7.59.0) (2027-01-02)


### Features

* **runner:** a job has GitHub App keys of its own, one for each repository ([00e907c](https://github.com/pksorensen/pks-cli/commit/00e907c46f76e040bf24ca71b22170f4e37bb05a))
* **runner:** gh in a job's container asks for a key itself, or says why it has none ([78175f5](https://github.com/pksorensen/pks-cli/commit/78175f54010a80a76176e5f90d4766f15de31a23))


### Bug Fixes

* **runner:** a clone asks for a GitHub credential only when it needs one ([065efbc](https://github.com/pksorensen/pks-cli/commit/065efbcbcf68df46f7f110f0d3e0c9501967ff03))

## [7.58.0](https://github.com/pksorensen/pks-cli/compare/v7.57.1...v7.58.0) (2027-01-02)


### Features

* **agentics:** a project's threads can use codex through the runner's Foundry login ([8e55361](https://github.com/pksorensen/pks-cli/commit/8e55361a4b179085b659e72af5ac6b8de262f92e))


### Bug Fixes

* **agentics:** a job's token stops working when the job ends ([c23fbf2](https://github.com/pksorensen/pks-cli/commit/c23fbf29dc353f7a1dced7bb3eb255d68e191eb6))

## [7.57.1](https://github.com/pksorensen/pks-cli/compare/v7.57.0...v7.57.1) (2026-12-31)


### Bug Fixes

* **runner:** keep the repository's .claude/settings.json and turn auto-memory off in stations ([fd6eeb5](https://github.com/pksorensen/pks-cli/commit/fd6eeb5365d3d9618085f943294200f03ed693ed))

## [7.57.0](https://github.com/pksorensen/pks-cli/compare/v7.56.0...v7.57.0) (2026-12-31)


### Features

* **runner:** report the state of pull requests that tasks wait for ([e6df4c1](https://github.com/pksorensen/pks-cli/commit/e6df4c1a5cb33fdf0ee0637e435b26d2415ea6b3))


### Bug Fixes

* **runner:** runners that share a GitHub login no longer ask for a new sign-in when one of them has just renewed it ([cea8db8](https://github.com/pksorensen/pks-cli/commit/cea8db8ada13558302bfdc0341b0f214053d0ce7))

## [7.56.0](https://github.com/pksorensen/pks-cli/compare/v7.55.0...v7.56.0) (2026-12-30)


### Features

* **runner:** threads on GitHub projects, with an App of your own if you want ([36bd124](https://github.com/pksorensen/pks-cli/commit/36bd124eb52d8b38c5b36d94c785872d78249f5e))

## [7.55.0](https://github.com/pksorensen/pks-cli/compare/v7.54.0...v7.55.0) (2026-12-30)


### Features

* **runner:** give every job its own platform token ([89e5429](https://github.com/pksorensen/pks-cli/commit/89e5429241812479766e133f82e625f68295c7bb))
* **runner:** refuse a devcontainer that asks for the runner's machine ([32e3a4c](https://github.com/pksorensen/pks-cli/commit/32e3a4c4b4900dc203b54fabe220b701e018cb5e))


### Bug Fixes

* **runner:** give a job that answers a chat its own token too ([d34b4ef](https://github.com/pksorensen/pks-cli/commit/d34b4effc02227f3a9f6c0864f75619ab2aa78dd))
* **runner:** keep chats working with job tokens, and refuse a devcontainer that cannot be read ([2b8bdc0](https://github.com/pksorensen/pks-cli/commit/2b8bdc0b092cb5b6b20cb74f9fb7cbcf2fad5090))
* **runner:** mask a job's own token in exported sessions ([472bf25](https://github.com/pksorensen/pks-cli/commit/472bf25af12a302dc527821760833d42e8861f7c))
* **runner:** the project chat works with the newest GPT models ([ea46d4c](https://github.com/pksorensen/pks-cli/commit/ea46d4c355ba6f6435ba086e08d6599bdd37acc8))

## [7.54.0](https://github.com/pksorensen/pks-cli/compare/v7.53.1...v7.54.0) (2026-12-30)


### Features

* **runner:** stream a code step's output to the job's build log while it runs ([dde244f](https://github.com/pksorensen/pks-cli/commit/dde244f47f8397f4a5d5959e68c7469866c38fa6))


### Bug Fixes

* **runner:** keep æ, ø, å whole when container output is read in pieces ([cf45286](https://github.com/pksorensen/pks-cli/commit/cf452862917ce04c5c083ff24fee5bc52f4a0a69))

## [7.53.1](https://github.com/pksorensen/pks-cli/compare/v7.53.0...v7.53.1) (2026-12-30)


### Bug Fixes

* **foundry:** reuse the access token instead of redeeming the sign-in for every model call ([49a5d37](https://github.com/pksorensen/pks-cli/commit/49a5d37af9adf0baa5bd167f493feaa3647a36e4))

## [7.53.0](https://github.com/pksorensen/pks-cli/compare/v7.52.0...v7.53.0) (2026-12-30)


### Features

* **brain:** one program for Tråde — `sessions watch` also receives messages and shows changes within seconds ([3c88b03](https://github.com/pksorensen/pks-cli/commit/3c88b037dbdb2905faf1fa9eefc904eb0f7a27c1))

## [7.52.0](https://github.com/pksorensen/pks-cli/compare/v7.51.2...v7.52.0) (2026-12-30)


### Features

* **runner:** code steps can call models, and run side by side when asked ([a24680b](https://github.com/pksorensen/pks-cli/commit/a24680ba36b3f05e8acc7a9ac4800833921c6d4a))

## [7.51.2](https://github.com/pksorensen/pks-cli/compare/v7.51.1...v7.51.2) (2026-12-30)


### Bug Fixes

* **runner:** hide a spawner-generated .devcontainer/ from AutoGit ([292229d](https://github.com/pksorensen/pks-cli/commit/292229d08bb62791867bd39a230bf985517138c4))

## [7.51.1](https://github.com/pksorensen/pks-cli/compare/v7.51.0...v7.51.1) (2026-12-30)


### Bug Fixes

* **runner:** refresh the operator's GitHub token before handing it to a job ([1288b9b](https://github.com/pksorensen/pks-cli/commit/1288b9b8e7ebcba232c9592188461e5d97efe592))

## [7.51.0](https://github.com/pksorensen/pks-cli/compare/v7.50.0...v7.51.0) (2026-12-30)


### Features

* **wsl:** choose a project from a list after sign-in ([2bd03c8](https://github.com/pksorensen/pks-cli/commit/2bd03c827a0b2dcba375017df8676137199c4b10))

## [7.50.0](https://github.com/pksorensen/pks-cli/compare/v7.49.0...v7.50.0) (2026-12-30)


### Features

* **wsl:** ask in Danish, and let a failed Claude sign-in be tried again ([ad4804a](https://github.com/pksorensen/pks-cli/commit/ad4804aa973f5ed886fdccd8f03e2fdc3db8cb4d))

## [7.49.0](https://github.com/pksorensen/pks-cli/compare/v7.48.0...v7.49.0) (2026-12-29)


### Features

* **brain:** Tråde inbox — `pks brain sessions listen` and `inbox` commands ([f095be6](https://github.com/pksorensen/pks-cli/commit/f095be65eb2592b9eb3c3ad7871a30eb2d3547a3))
* **runner:** Agentics Runner for Windows, and a first job and Claude login that beginners can finish ([549b7cf](https://github.com/pksorensen/pks-cli/commit/549b7cffa8fac991da6e6468c6eb308659ee964f))


### Bug Fixes

* **brain:** inbox refuses a session without procStart, matches the id line exactly, honours the server's poll wait ([ca1d33c](https://github.com/pksorensen/pks-cli/commit/ca1d33c05298d8d007597ba1eb9f9338bd14e11d))

## [7.48.0](https://github.com/pksorensen/pks-cli/compare/v7.47.0...v7.48.0) (2026-12-29)


### Features

* **threads:** a project's threads run side by side ([75b4acc](https://github.com/pksorensen/pks-cli/commit/75b4acc3d6344c862b22f39433e860f5f88585f2))

## [7.47.0](https://github.com/pksorensen/pks-cli/compare/v7.46.0...v7.47.0) (2026-12-28)


### Features

* **threads:** pks agentics thread answer ([eed1109](https://github.com/pksorensen/pks-cli/commit/eed1109e4521dc736b4c1e69aba763ccd03e3b68))


### Bug Fixes

* **runner:** a chat that names no model gets the machine's own default ([70cd886](https://github.com/pksorensen/pks-cli/commit/70cd886026fdd78e660f4b470c799143137f547a))
* **threads:** vibecast 0.1.44, which never loses the conversation ([00fa3da](https://github.com/pksorensen/pks-cli/commit/00fa3da1e1396b0549da27867fbf701abd2a7ff3))

## [7.46.0](https://github.com/pksorensen/pks-cli/compare/v7.45.0...v7.46.0) (2026-12-28)


### Features

* **brain:** sessions ship a picture already drawn for them, from seed/thumbs ([19709f7](https://github.com/pksorensen/pks-cli/commit/19709f79be2be9ce56937a0a1e67e434f0ea52da))

## [7.45.0](https://github.com/pksorensen/pks-cli/compare/v7.44.0...v7.45.0) (2026-12-28)


### Features

* **agentics:** pks agentics thread starts, reads and continues a project's threads ([436dc44](https://github.com/pksorensen/pks-cli/commit/436dc44e88d6dea9441e14a19a542ec2878163ee))
* **runner:** keep a task's files between jobs, and end a job with the agent's turn ([330c3d7](https://github.com/pksorensen/pks-cli/commit/330c3d750843fa614f5dff6ac6f2eb6715e2022c))


### Bug Fixes

* **runner:** an old job can never keep the runner from new ones ([0164714](https://github.com/pksorensen/pks-cli/commit/016471456e99a6737e96032b4f690925348192ec))
* **runner:** report a job that a stopped runner left behind ([51bc53a](https://github.com/pksorensen/pks-cli/commit/51bc53a44bc7b4813d2dd0005fef02b9d5fd8c42))
* **runner:** stop the agent of a job that is reported as left behind ([c2e93cb](https://github.com/pksorensen/pks-cli/commit/c2e93cb389e05f660af9d499c83dc1bd167c7298))

## [7.44.0](https://github.com/pksorensen/pks-cli/compare/v7.43.0...v7.44.0) (2026-12-28)


### Features

* **brain:** pks brain sessions — keep the Tråde overview on agentics.dk current ([cb936ed](https://github.com/pksorensen/pks-cli/commit/cb936eda5a4fc2c577b56239ffa3451295f88e19))
* **brain:** pks brain wrapped — a year of sessions as an openable folder, with --upload and --upload-only ([8da7170](https://github.com/pksorensen/pks-cli/commit/8da7170fea988f865e16cfdd79982f31c8cb12bb))

## [7.43.0](https://github.com/pksorensen/pks-cli/compare/v7.42.1...v7.43.0) (2026-12-27)


### Features

* **runner:** tell the platform which models a thread can use ([65d26e7](https://github.com/pksorensen/pks-cli/commit/65d26e7100b123a5db4033d455c21c0b09d48b47))

## [7.42.1](https://github.com/pksorensen/pks-cli/compare/v7.42.0...v7.42.1) (2026-12-27)


### Bug Fixes

* **runner:** a request that times out no longer stops the runner ([b161dbc](https://github.com/pksorensen/pks-cli/commit/b161dbc14c977b697919efb3ffffa002b22f19b8))
* **runner:** a request that times out no longer stops the runner ([2465a92](https://github.com/pksorensen/pks-cli/commit/2465a92204c8a05e960b8b2d22f3b40b33fbd448))

## [7.42.0](https://github.com/pksorensen/pks-cli/compare/v7.41.0...v7.42.0) (2026-12-27)


### Features

* **runner:** agent threads run on a project's ordinary runner ([1024190](https://github.com/pksorensen/pks-cli/commit/10241905f26c56ac1037052ad6f87e1250b15031))
* **runner:** agent threads run on a project's ordinary runner ([5201846](https://github.com/pksorensen/pks-cli/commit/5201846d04393fc4cb6daa8b69a13674f04aa220))

## [7.41.0](https://github.com/pksorensen/pks-cli/compare/v7.40.0...v7.41.0) (2026-12-26)


### Features

* **runner:** run --threads serves long-lived agent threads ([#208](https://github.com/pksorensen/pks-cli/issues/208)) ([6a5148b](https://github.com/pksorensen/pks-cli/commit/6a5148b8318b324b5d7bb5dbcbbf244feb32be6b))

## [7.40.0](https://github.com/pksorensen/pks-cli/compare/v7.39.0...v7.40.0) (2026-12-22)


### Features

* **aipp:** an app served by pks aipp can use a project's meetings, and transcribe ([3956eb0](https://github.com/pksorensen/pks-cli/commit/3956eb0ce4962ee7a32d9ab5084f446c2eaa1d29))

## [7.39.0](https://github.com/pksorensen/pks-cli/compare/v7.38.0...v7.39.0) (2026-12-21)


### Features

* **aipp:** pks aipp runs a local AI endpoint without keys, with your own access behind it ([5ad61fb](https://github.com/pksorensen/pks-cli/commit/5ad61fbda1567296d3d197f6c4a8de4dc0960d63))

## [7.38.0](https://github.com/pksorensen/pks-cli/compare/v7.37.1...v7.38.0) (2026-12-21)


### Features

* **codex:** connect fetches the key and `pks codex open` starts Codex with it ([ea3ad20](https://github.com/pksorensen/pks-cli/commit/ea3ad20e4e42838f0bb10292363e7cc7c57f6f04))


### Bug Fixes

* **login:** browser sign-in on localhost works on Linux and macOS with IPv6 ([c74ed72](https://github.com/pksorensen/pks-cli/commit/c74ed7223fef3b148add3e606eaead29e1c6278b))
* **runner:** two runs swapping runners no longer kills both containers ([f0ab255](https://github.com/pksorensen/pks-cli/commit/f0ab2556b4f0f1ce29d0721edd34d6e52342f65b))

## [7.37.1](https://github.com/pksorensen/pks-cli/compare/v7.37.0...v7.37.1) (2026-12-20)


### Bug Fixes

* **github:** only a 401 deletes the stored token, not a spent rate limit ([962bfd1](https://github.com/pksorensen/pks-cli/commit/962bfd1f911179c0da738af3b33bba885664f501))

## [7.37.0](https://github.com/pksorensen/pks-cli/compare/v7.36.2...v7.37.0) (2026-12-20)


### Features

* **github:** revalidate GETs with ETags so 304s spare the rate limit ([3e49db6](https://github.com/pksorensen/pks-cli/commit/3e49db60496d5b2ddfad604d8b816222046e4988))

## [7.36.2](https://github.com/pksorensen/pks-cli/compare/v7.36.1...v7.36.2) (2026-12-20)


### Bug Fixes

* **runner:** install ICU in Ubuntu and only count a pks that starts ([f455bc6](https://github.com/pksorensen/pks-cli/commit/f455bc641b136f760e16e7b55f7169574c7c3207))

## [7.36.1](https://github.com/pksorensen/pks-cli/compare/v7.36.0...v7.36.1) (2026-12-20)


### Bug Fixes

* **runner:** stop for a restart when Ubuntu is not there after wsl --install ([ed6c6a4](https://github.com/pksorensen/pks-cli/commit/ed6c6a4acac06a481502d41d347b0623d63a747b))

## [7.36.0](https://github.com/pksorensen/pks-cli/compare/v7.35.1...v7.36.0) (2026-12-20)


### Features

* **runner:** a running daemon picks up repositories switched on or off ([ae165ae](https://github.com/pksorensen/pks-cli/commit/ae165aeee85c2f77bcc0c71ca74572236b3b3a07))

## [7.35.1](https://github.com/pksorensen/pks-cli/compare/v7.35.0...v7.35.1) (2026-12-20)


### Bug Fixes

* **agentics-runner:** --no-prompt no longer stops at the startup cleanup question ([5764b55](https://github.com/pksorensen/pks-cli/commit/5764b55795ae06a7cbbc75146fcc05d127e1b3ac))

## [7.35.0](https://github.com/pksorensen/pks-cli/compare/v7.34.0...v7.35.0) (2026-12-20)


### Features

* **runner:** claim jobs with a git ref so several runner machines can share repositories ([3a8ebc7](https://github.com/pksorensen/pks-cli/commit/3a8ebc7cca1e0da9f230ecce621765fad951004c))

## [7.34.0](https://github.com/pksorensen/pks-cli/compare/v7.33.2...v7.34.0) (2026-12-20)


### Features

* **machine:** connect and copy by label; find Windows machines by their full host name ([01e0b4b](https://github.com/pksorensen/pks-cli/commit/01e0b4b40187718243d3545edc5864b2442d8610))

## [7.33.2](https://github.com/pksorensen/pks-cli/compare/v7.33.1...v7.33.2) (2026-12-20)


### Bug Fixes

* **runner:** init installs Node.js 22 and the devcontainer CLI on a fresh Linux host ([406e528](https://github.com/pksorensen/pks-cli/commit/406e528f789a5aacb092eaf4e81de2d99a1b8e54))

## [7.33.1](https://github.com/pksorensen/pks-cli/compare/v7.33.0...v7.33.1) (2026-12-20)


### Bug Fixes

* **machine:** pass the account name to Get-LocalUser in the Access step ([924e9a2](https://github.com/pksorensen/pks-cli/commit/924e9a298be13670663247306df8e96397940b0e))

## [7.33.0](https://github.com/pksorensen/pks-cli/compare/v7.32.2...v7.33.0) (2026-12-19)


### Features

* **runner:** init on Windows sets up WSL2 with a chosen engine and continues inside it ([9917c1c](https://github.com/pksorensen/pks-cli/commit/9917c1c54dca0b4cecbb4642228d95402023fec8))


### Bug Fixes

* **machine:** keep wrapped PowerShell messages whole; ask before tailscale up --reset ([11d116a](https://github.com/pksorensen/pks-cli/commit/11d116a625cecff9ebbb49d76dd6fecb6afe794e))

## [7.32.2](https://github.com/pksorensen/pks-cli/compare/v7.32.1...v7.32.2) (2026-12-19)


### Bug Fixes

* **machine:** reset PSModulePath for powershell.exe started from pwsh ([1a5bfc7](https://github.com/pksorensen/pks-cli/commit/1a5bfc7828a50ba1a7a2f53eda7825fb33ae3d6f))

## [7.32.1](https://github.com/pksorensen/pks-cli/compare/v7.32.0...v7.32.1) (2026-12-19)


### Bug Fixes

* **machine:** join Tailscale without requesting tag:pks-machine ([7f5ff7d](https://github.com/pksorensen/pks-cli/commit/7f5ff7d0b9ff59626c60f8cc2266b2d7c14525b9))
* **machine:** retry tailscale up with --reset when earlier settings block it ([2069865](https://github.com/pksorensen/pks-cli/commit/2069865c3caa8a125e7f0fb917e44ff3d59bef1b))

## [7.32.0](https://github.com/pksorensen/pks-cli/compare/v7.31.2...v7.32.0) (2026-12-19)


### Features

* **machine:** a rerun of enroll continues with last time's values ([f78aadb](https://github.com/pksorensen/pks-cli/commit/f78aadb587a6dfad5f2ef869be152d63ae1dbfd0))

## [7.31.2](https://github.com/pksorensen/pks-cli/compare/v7.31.1...v7.31.2) (2026-12-19)


### Bug Fixes

* **machine:** catch an OpenSSH install without an sshd service, before and after ([eaacf43](https://github.com/pksorensen/pks-cli/commit/eaacf43f6842fb516fd69ce64f501da37970111e))

## [7.31.1](https://github.com/pksorensen/pks-cli/compare/v7.31.0...v7.31.1) (2026-12-19)


### Bug Fixes

* **machine:** install OpenSSH Server with dism.exe ([11bce82](https://github.com/pksorensen/pks-cli/commit/11bce82b015dcde01dda3a18115d160454528cdf))
* **machine:** show Windows' own progress while OpenSSH Server installs ([404f83a](https://github.com/pksorensen/pks-cli/commit/404f83a66430b3853c6424cd096f6ee068781a35))

## [7.31.0](https://github.com/pksorensen/pks-cli/compare/v7.30.0...v7.31.0) (2026-12-19)


### Features

* **machine:** guided enroll with progress; account sa-agentics, folder in the user profile ([5a6db49](https://github.com/pksorensen/pks-cli/commit/5a6db4946e957edcd9a09bc8362addde189952c7))
* **release:** smaller pks binaries — drop ReadyToRun, ship a _dotnet variant ([a90db20](https://github.com/pksorensen/pks-cli/commit/a90db208ec28f2319cfbc427c5d158ff6f9e22d9))

## [7.30.0](https://github.com/pksorensen/pks-cli/compare/v7.29.0...v7.30.0) (2026-12-19)


### Features

* **machine:** enroll offers to install Tailscale ([c9f744e](https://github.com/pksorensen/pks-cli/commit/c9f744e9764e22eaa7f2cf7807e89e965c8c2777))

## [7.29.0](https://github.com/pksorensen/pks-cli/compare/v7.28.0...v7.29.0) (2026-12-19)


### Features

* **machine:** pks machine enroll/unenroll/list/connect/copy — consent-gated SSH via pks-agent-signer ([f5f7936](https://github.com/pksorensen/pks-cli/commit/f5f793699c78f1a1a305b5015fced68a39d3c621))

## [7.28.0](https://github.com/pksorensen/pks-cli/compare/v7.27.1...v7.28.0) (2026-12-19)


### Features

* **runner:** `pks github runner init` takes a fresh machine to a ready runner ([dcce54b](https://github.com/pksorensen/pks-cli/commit/dcce54bcad9d515bed05edf263582711fba9b42c))

## [7.27.1](https://github.com/pksorensen/pks-cli/compare/v7.27.0...v7.27.1) (2026-12-18)


### Bug Fixes

* **coolify-deploy:** survive throttled or non-JSON polls instead of dying in jq ([9274ecd](https://github.com/pksorensen/pks-cli/commit/9274ecdaa7ea56ef7c9dcb332c0a21cabaa626a0))
* **runner:** cache the broker's Coolify lookup and fail loudly when it is throttled ([4f07efd](https://github.com/pksorensen/pks-cli/commit/4f07efd7f670dabe5d001b34945b8c5be2c7a562))
* **runner:** wait for redirected output before reading it; retry the devcontainer CLI check ([09fddb7](https://github.com/pksorensen/pks-cli/commit/09fddb78daddfbb2e80a476670295a48a6f224c7))

## [7.27.0](https://github.com/pksorensen/pks-cli/compare/v7.26.0...v7.27.0) (2026-12-13)


### Features

* **runner:** periodic cleanup of stale job containers while the runner is up ([0ed97aa](https://github.com/pksorensen/pks-cli/commit/0ed97aa7b06a671f11729741b8394e9f319aedaf))


### Bug Fixes

* **runner:** bound jobs on a sponsor runner use the sponsor's Claude volume ([9d384ce](https://github.com/pksorensen/pks-cli/commit/9d384ce6637a13f4ab8a16f9fd86789052ad488b))
* **runner:** withhold every GitHub credential from a job bound to a hosted repository ([da3adf9](https://github.com/pksorensen/pks-cli/commit/da3adf9c48a67a0a2bf10e0bb5e90aaa39f5fe76))

## [7.26.0](https://github.com/pksorensen/pks-cli/compare/v7.25.0...v7.26.0) (2026-12-09)


### Features

* **ai:** on Windows, codex config also stores the key as a user variable, so the ChatGPT app finds it after a restart ([7122aaa](https://github.com/pksorensen/pks-cli/commit/7122aaa73ddbf6e46014f97ca1f04da565efc702))
* **ai:** pks ai codex open, Codex Desktop for one project in a home and folder of its own ([086ed28](https://github.com/pksorensen/pks-cli/commit/086ed28bd7b7611b4acc0097e7f8603c18a28fd0))

## [7.25.0](https://github.com/pksorensen/pks-cli/compare/v7.24.1...v7.25.0) (2026-12-08)


### Features

* **ai:** models, usage, project attributes, pipeline and the MCP server in Codex ([04081e6](https://github.com/pksorensen/pks-cli/commit/04081e6044a95b504eadc2a34a8805ff55852592))
* **ai:** pks ai, a client for ai-platform/1 platforms ([b003bc5](https://github.com/pksorensen/pks-cli/commit/b003bc5ffb85ca0b643aa24b40af35189cb3d154))


### Bug Fixes

* **ai:** origin rules, profile-only Codex config, and joining existing projects ([7bdc620](https://github.com/pksorensen/pks-cli/commit/7bdc620370838d4378827524fa935b927b07f80d))
* **ai:** print "Picker [#1](https://github.com/pksorensen/pks-cli/issues/1)  &lt;p&gt;" as contracted, and default the MCP server when discovery lists it without details ([4c9f736](https://github.com/pksorensen/pks-cli/commit/4c9f7365a8671964a447845bd596a5025a3e50ec))
* **ai:** refuse a cross-origin token-exchange endpoint, keep the key line as contracted ([b757045](https://github.com/pksorensen/pks-cli/commit/b757045db03b90d10838c5e188e078122754e6b5))

## [7.24.1](https://github.com/pksorensen/pks-cli/compare/v7.24.0...v7.24.1) (2026-12-05)


### Bug Fixes

* **runner:** a station that pushes itself gets its git.agentics.dk token too ([dbf59b7](https://github.com/pksorensen/pks-cli/commit/dbf59b773d2865b29038de92bd18f3ff2a059545))

## [7.24.0](https://github.com/pksorensen/pks-cli/compare/v7.23.0...v7.24.0) (2026-12-04)


### Features

* **ms-graph:** named profiles, so a second tenant no longer replaces the first ([eb0cf52](https://github.com/pksorensen/pks-cli/commit/eb0cf52badfd2142604b6a20502ff85d55bafc3b))


### Bug Fixes

* **brain:** daemon pushes at the level it exported ([2a53976](https://github.com/pksorensen/pks-cli/commit/2a53976ee3f7d0f61944cb080229c9b92b889273))
* **runner:** a job's git.agentics.dk repo gets its own token, never the operator's GitHub token ([be2ea7f](https://github.com/pksorensen/pks-cli/commit/be2ea7f13a70110c342f266db52672faefb2228e))

## [7.23.0](https://github.com/pksorensen/pks-cli/compare/v7.22.0...v7.23.0) (2026-12-04)


### Features

* **runner:** `runner run --sponsor <owner>` serves a sponsor and every owner it provisioned ([e223c88](https://github.com/pksorensen/pks-cli/commit/e223c88f9c980915deefd854cd49147c4fe59859))


### Bug Fixes

* **runner:** a half-built devcontainer is never kept warm ([542418a](https://github.com/pksorensen/pks-cli/commit/542418a630b963be99ef0b3ca619b136435874e1))
* **runner:** give the agent a git credential helper inside its devcontainer ([02f4066](https://github.com/pksorensen/pks-cli/commit/02f40667addbb4be04fc8685eb5b86e0757b17c5))
* **runner:** register's repo-access check sent "Bearer ***" ([21feb9c](https://github.com/pksorensen/pks-cli/commit/21feb9cd03bf58b6cbed8cf6e719189c93d09968))
* **runner:** standard-devcontaineren skal være Node 22, ellers parkerer jobbet ([abe1d14](https://github.com/pksorensen/pks-cli/commit/abe1d1413fb0c5393a4c0718815a062c10c34459))
* **runner:** tomgangstjekket optog en rude der ikke findes, så fastlåste job meldte success ([0a1ce37](https://github.com/pksorensen/pks-cli/commit/0a1ce37661bc79e24a55253d951a1ef4df31e8f0))

## [7.22.0](https://github.com/pksorensen/pks-cli/compare/v7.21.0...v7.22.0) (2026-11-23)


### Features

* **runner:** code_step-jobs får linjens filer, og .agentics/scripts er eksekverbare ([d747542](https://github.com/pksorensen/pks-cli/commit/d7475421b3b083933afc178d69482bc287cb5ac4))

## [7.21.0](https://github.com/pksorensen/pks-cli/compare/v7.20.0...v7.21.0) (2026-11-23)


### Features

* Hetzner Cloud VM provider and the image --input/--size flags, off a stale local branch ([#169](https://github.com/pksorensen/pks-cli/issues/169)) ([e5be394](https://github.com/pksorensen/pks-cli/commit/e5be39420113d473ec74131b5e84938cc4d0706f))
* **runner:** register many projects, start once ([#168](https://github.com/pksorensen/pks-cli/issues/168)) ([4673515](https://github.com/pksorensen/pks-cli/commit/467351522dfac4c5542244f0e956bdbddc0d6d34))

## [7.20.0](https://github.com/pksorensen/pks-cli/compare/v7.19.0...v7.20.0) (2026-11-23)


### Features

* **runner:** code_step jobs — run one command in the job container ([a8ceba3](https://github.com/pksorensen/pks-cli/commit/a8ceba3ab9933e8d2a8b928c3380e45777b1b5d6))

## [7.19.0](https://github.com/pksorensen/pks-cli/compare/v7.18.0...v7.19.0) (2026-11-20)


### Features

* **agentics:** runner support for an embedded ALP server ([1e1384b](https://github.com/pksorensen/pks-cli/commit/1e1384b084503b6d5cb05984ad5773097e0f085c))
* **agentics:** runner support for an embedded ALP server ([9b9f26b](https://github.com/pksorensen/pks-cli/commit/9b9f26bf505ac35575da439ce0f1fd4e4dce2940))


### Bug Fixes

* **agentics:** never overwrite the repository's own CLAUDE.md in spawn mode ([0e34fd7](https://github.com/pksorensen/pks-cli/commit/0e34fd7084be2efb1bd75c5d6d668375a64edfb5))

## [7.18.0](https://github.com/pksorensen/pks-cli/compare/v7.17.0...v7.18.0) (2026-11-15)


### Features

* **agentics:** fetch --files, comment and comments for a registered agent ([#162](https://github.com/pksorensen/pks-cli/issues/162)) ([be6c0df](https://github.com/pksorensen/pks-cli/commit/be6c0df4e5f383a780dd1c7f0de47963f196275e))

## [7.17.0](https://github.com/pksorensen/pks-cli/compare/v7.16.1...v7.17.0) (2026-11-14)


### Features

* **agentics:** let an AI agent join an artifact invite with its own key ([#160](https://github.com/pksorensen/pks-cli/issues/160)) ([5febeb8](https://github.com/pksorensen/pks-cli/commit/5febeb8c9a5767f2bc03ce2c2f211502f4af5cbb))

## [7.16.1](https://github.com/pksorensen/pks-cli/compare/v7.16.0...v7.16.1) (2026-11-14)


### Bug Fixes

* **codex:** sign in against the resource, not against the document's address ([#158](https://github.com/pksorensen/pks-cli/issues/158)) ([522faf8](https://github.com/pksorensen/pks-cli/commit/522faf8e9425e9c88ce5c05553308186e0ea5969))

## [7.16.0](https://github.com/pksorensen/pks-cli/compare/v7.15.0...v7.16.0) (2026-11-14)


### Features

* **codex:** pks codex connect — the Agent Setup Protocol client ([#156](https://github.com/pksorensen/pks-cli/issues/156)) ([dd64e2e](https://github.com/pksorensen/pks-cli/commit/dd64e2ef9a9705dc46252d787f3c3c078baed06e))

## [7.15.0](https://github.com/pksorensen/pks-cli/compare/v7.14.0...v7.15.0) (2026-11-14)


### Features

* **actions:** report-dependencies reports an SBOM to Agentics Exposure ([6b518b3](https://github.com/pksorensen/pks-cli/commit/6b518b39ba680bbf1a2e50a20efd6c7ef240c633))
* **runner:** mcp_task job type for host-allowlisted stdio MCP servers ([#155](https://github.com/pksorensen/pks-cli/issues/155)) ([25bc851](https://github.com/pksorensen/pks-cli/commit/25bc851bea6e35ac1b01c50a7903ad34ff5814c7))


### Bug Fixes

* **build:** two warnings-as-errors that were hiding behind the failed restore ([dbe570b](https://github.com/pksorensen/pks-cli/commit/dbe570b7206fe317c267ac45f175ca7fe8cf87b9))
* **deps:** pin the two vulnerable transitives NuGet audit fails on ([0a74714](https://github.com/pksorensen/pks-cli/commit/0a74714fb0ad37f8a0396d140b97aae4e0b42ad9))

## [7.14.0](https://github.com/pksorensen/pks-cli/compare/v7.13.0...v7.14.0) (2026-11-05)


### Features

* **vm:** pks vm codex sync-config moves a local Codex config onto a box ([#151](https://github.com/pksorensen/pks-cli/issues/151)) ([ed92f71](https://github.com/pksorensen/pks-cli/commit/ed92f71a4c037855117c4235191292bbbed4be68))

## [7.13.0](https://github.com/pksorensen/pks-cli/compare/v7.12.0...v7.13.0) (2026-11-03)


### Features

* **proxy:** pks proxy serves local dev servers over HTTPS on real hostnames ([fdb91d8](https://github.com/pksorensen/pks-cli/commit/fdb91d8f7a409955b7de79ac1f2d0753df3372a9))

## [7.12.0](https://github.com/pksorensen/pks-cli/compare/v7.11.0...v7.12.0) (2026-11-03)


### Features

* **vm:** make a box Codex-ready and write the ssh alias for it ([#148](https://github.com/pksorensen/pks-cli/issues/148)) ([7792e06](https://github.com/pksorensen/pks-cli/commit/7792e06002a64a3756cbb2f47fdda5fc8e6f418d))


### Bug Fixes

* **ssh:** send the remote command as one argv element, not a quoted string ([#148](https://github.com/pksorensen/pks-cli/issues/148)) ([7792e06](https://github.com/pksorensen/pks-cli/commit/7792e06002a64a3756cbb2f47fdda5fc8e6f418d))

## [7.11.0](https://github.com/pksorensen/pks-cli/compare/v7.10.0...v7.11.0) (2026-10-30)


### Features

* **models:** speaker-eres2net in the catalog, single-file downloads, checksums and --yes ([a753af2](https://github.com/pksorensen/pks-cli/commit/a753af2de75be583592e07c0a4581a67347e0e49))


### Bug Fixes

* **runner:** refuse an ambiguous Coolify deploy instead of picking the first candidate ([b756016](https://github.com/pksorensen/pks-cli/commit/b7560163f4d080b6e8cd8850162c54b43a5735c4))

## [7.10.0](https://github.com/pksorensen/pks-cli/compare/v7.9.0...v7.10.0) (2026-10-28)


### Features

* **devcontainer:** list --remote &lt;target&gt; and new `sessions` command for non-interactive polling ([a02bc0e](https://github.com/pksorensen/pks-cli/commit/a02bc0ed9a63f4a991564634860af521f391f1ea))
* **foundry:** model catalog at /pks/v1/models and `pks foundry models` ([e7837b6](https://github.com/pksorensen/pks-cli/commit/e7837b66d881be9036c3672a946109945f1d5897))
* **gateway:** route /pks/v1/chat/completions by model across every registered provider; union catalog on every proxy ([10c65fd](https://github.com/pksorensen/pks-cli/commit/10c65fd08555e208335d2ffdabd8cb6ec5ae9788))
* **models:** catalog across every registered provider, served by every exec proxy ([4d6288e](https://github.com/pksorensen/pks-cli/commit/4d6288ecca6283eba48a8e2e8c600076ec805a2a))

## [7.9.0](https://github.com/pksorensen/pks-cli/compare/v7.8.0...v7.9.0) (2026-10-22)


### Features

* **exec:** credential proxy placeholders with WebSocket pass-through ([0a1b62b](https://github.com/pksorensen/pks-cli/commit/0a1b62bc7a9a6c2f9b05802d06194ce747ae77b4))

## [7.8.0](https://github.com/pksorensen/pks-cli/compare/v7.7.0...v7.8.0) (2026-10-08)


### Features

* **ssh:** offer PIM activation when starting the VM from ssh connect and devcontainer spawn ([bf9b747](https://github.com/pksorensen/pks-cli/commit/bf9b747dee8951dd1cb8e8694b9a93117aab882f))
* **storage:** report progress and missing choices when there is no terminal ([fb7079a](https://github.com/pksorensen/pks-cli/commit/fb7079a3561918d6bde2657d7bee31859a6d9310))
* **vm:** offer PIM activation on 403 in start, stop and destroy ([01097c4](https://github.com/pksorensen/pks-cli/commit/01097c44dc93ca9dc1873b21948ad40d26daf670))
* **vm:** pks vm open-port opens inbound TCP ports on the VM's NSG ([6a6c21f](https://github.com/pksorensen/pks-cli/commit/6a6c21f3cacc80115d4f42b23f8b4f307146a94d))


### Bug Fixes

* **cli:** explain "Invalid long option name" when a flag and its value are one argument ([45d407d](https://github.com/pksorensen/pks-cli/commit/45d407d505ae3960271ef96f7f1a6626877e0283))


### Performance Improvements

* **storage:** only walk the directories the sync globs can reach ([0967dcd](https://github.com/pksorensen/pks-cli/commit/0967dcd82eb327c2ed34ec0b3f9c26bb8636825b))

## [7.7.0](https://github.com/pksorensen/pks-cli/compare/v7.6.0...v7.7.0) (2026-09-29)


### Features

* **vm:** snapshot a VM's baseline and reset it back to that ([98afa84](https://github.com/pksorensen/pks-cli/commit/98afa844a41f7cfd94c1786fe0d906e0db712ecd))

## [7.6.0](https://github.com/pksorensen/pks-cli/compare/v7.5.0...v7.6.0) (2026-09-29)


### Features

* **acs:** pks acs init/status/sms send and an sms runner capability ([730ab7f](https://github.com/pksorensen/pks-cli/commit/730ab7fbf81b67764e74e96ec8b15e60b3f09761))
* **actions:** publish-assembly-line composite action (marketplace trusted publishing) ([2f98d4b](https://github.com/pksorensen/pks-cli/commit/2f98d4b4e41c16af421b61cbbb1049f2be8115a6))
* **providers:** idempotent `pks providers init` for host-wide model setup ([d19a2b0](https://github.com/pksorensen/pks-cli/commit/d19a2b01de363c0f9d7ee4192ba44abba4d5a49a))
* **providers:** pick providers from one checklist instead of a question each ([a21138b](https://github.com/pksorensen/pks-cli/commit/a21138b94ce90b1e3df32c951fdd432764b1d60b))
* **runner:** host runner for a self-hosted installation ([1af83c2](https://github.com/pksorensen/pks-cli/commit/1af83c23b2d7b46249d3cefbf62dd4854a5ce104))
* **runtime:** add extensible capability host ([#139](https://github.com/pksorensen/pks-cli/issues/139)) ([1a20781](https://github.com/pksorensen/pks-cli/commit/1a20781c7d19d7eb4ee298f6dd6a3a94aa6dd95e))
* **speech:** add provider-neutral realtime transcription runtime ([9e9810a](https://github.com/pksorensen/pks-cli/commit/9e9810a3938fd2d7519cf0273cb8e41ff8a2e53d))
* **typesafe:** pks typesafe init/allow/ask + Jev proxy on the credential socket ([ed664f8](https://github.com/pksorensen/pks-cli/commit/ed664f8408d240ca86022479011b6b34e852b64b))


### Bug Fixes

* **acs:** GSM-7 truncation marker and a status warning for narrowed runner profiles ([3754312](https://github.com/pksorensen/pks-cli/commit/37543123f93d0e347927fdd2d9c690aa24e400bc))
* **acs:** one public constructor, so the runner command can be built ([9485e60](https://github.com/pksorensen/pks-cli/commit/9485e6052499cd992ebc90ee82f3287faf878c48))
* **actions:** publish-assembly-line counts working stations only, truncates error bodies ([3136caa](https://github.com/pksorensen/pks-cli/commit/3136caa487cbbd8879c0c8d1f31321aa23648e00))
* **coolify-deploy:** match the scp form of git_repository in direct mode ([a674309](https://github.com/pksorensen/pks-cli/commit/a6743095c9081d01ad606c2feee9a4a1dd477465))
* **coolify-deploy:** preserve string build logs ([e678e08](https://github.com/pksorensen/pks-cli/commit/e678e0856ee72b8dff3e4d8430640853e1d27ede))
* **coolify:** direct mode POSTs to /api/v1/deploy like the proxy already does ([9db04a3](https://github.com/pksorensen/pks-cli/commit/9db04a3e32ff5af2e88559a098c3cdbfd426d36d))
* **coolify:** resolve the deploy target exactly, and let a repo deploy an app it does not own ([8acb48b](https://github.com/pksorensen/pks-cli/commit/8acb48bfe122599e51a77540c84154b88c35b7ed))
* **github:** an option template Spectre can parse ([2d0d472](https://github.com/pksorensen/pks-cli/commit/2d0d472873cb66a178866d5d934810396ce634dd))
* **runner:** 'runner start' reports a host runner that does not stay up ([bfd6849](https://github.com/pksorensen/pks-cli/commit/bfd6849742056a2c551b648eb11c1cbd1e5e81c6))
* **runner:** drop the half-committed process-scanner hunks so main builds again ([dc51eb4](https://github.com/pksorensen/pks-cli/commit/dc51eb400314b69ed55ff89f22387ec7b0b103f7))
* **runner:** stop the host runner and its children with SIGINT ([0fd3677](https://github.com/pksorensen/pks-cli/commit/0fd3677b31b5b3f17556e968d4d931428e11ffe1))

## [7.5.0](https://github.com/pksorensen/pks-cli/compare/v7.4.0...v7.5.0) (2026-09-17)


### Features

* **azure:** resource registry with enabled flags + legacy key migration ([20c07e7](https://github.com/pksorensen/pks-cli/commit/20c07e744be2d4fbd3c0bacfcbc6b6a3b6687a44))
* **azure:** tenant-keyed credential store with fileshare token migration ([b77a39d](https://github.com/pksorensen/pks-cli/commit/b77a39d968f97b749460cee40cad64a67af152a9))
* **init:** shared multi-select init flow for loganalytics/appinsights/fileshare ([9578375](https://github.com/pksorensen/pks-cli/commit/95783751476d7be067a3c31c0f7fbfa87e43aeef))
* **kusto,otel:** fan out over enabled resources; additive workspace/resource fields ([48c847e](https://github.com/pksorensen/pks-cli/commit/48c847eda9932f96792bb8c01768b662edaf22bb))
* **runner:** /git-credential refuses by default, and the two false refusals are closed ([aa87579](https://github.com/pksorensen/pks-cli/commit/aa87579c1b192abeeeb8a96192a183050ef01b06))
* **runner:** fetch the GitHub App key from the vault, so `runner run` is the whole command ([7b6a8ea](https://github.com/pksorensen/pks-cli/commit/7b6a8ea053c1c690bcb7612646a6b273caffad87))
* **runner:** give every ALP job its own bearer for the credential socket, and log what it asks for ([d528392](https://github.com/pksorensen/pks-cli/commit/d528392c0669babe67954a6bf382cceee125d98a))
* **runner:** give gh the App identity so PRs are authored by the bot ([8a566f5](https://github.com/pksorensen/pks-cli/commit/8a566f5c5eef05f30b4ee3188eeb710a361518bd))
* **runner:** mint short-lived repo-scoped GitHub App tokens ([ec09a39](https://github.com/pksorensen/pks-cli/commit/ec09a39742d364f2daf8bbb96b80b91a6ef86f93))
* **runner:** serve GitHub App tokens scoped to the repo git asks for ([4fb93cb](https://github.com/pksorensen/pks-cli/commit/4fb93cbe0b02361fd9cb6cc0570e077e0378f6b0))
* **storage:** list/sync/ls/rm across all enabled storage accounts ([5a48172](https://github.com/pksorensen/pks-cli/commit/5a4817259d71900f889102c13ea064fcf30f4f67))


### Bug Fixes

* **agentics:** forward runner default model to chat backends ([8c31d5e](https://github.com/pksorensen/pks-cli/commit/8c31d5e476f429d8c5e27d9aa4361a27e23c1e7c))
* **runner:** close the three ways App mode degraded to the operator ([dcf5fa1](https://github.com/pksorensen/pks-cli/commit/dcf5fa15ec765c56a8f4ce43079ed99123423f99))
* **runner:** the guided vault ceremony has to be commands that actually run ([18def25](https://github.com/pksorensen/pks-cli/commit/18def25753c4748ed27ba4df7f2fbefe29ca4371))
* **runner:** the vault ceremony wrote its script where dind cannot see it ([8a09539](https://github.com/pksorensen/pks-cli/commit/8a095398b9589ea822c58d7e9daa2d3090759455))

## [7.4.0](https://github.com/pksorensen/pks-cli/compare/v7.3.0...v7.4.0) (2026-09-06)


### Features

* **runner:** give a station one variable per vault grant ([5584359](https://github.com/pksorensen/pks-cli/commit/55843592667f99febad2b299b873d8e8567aa698))
* **runner:** let a station enrol its own vault identity ([1374954](https://github.com/pksorensen/pks-cli/commit/1374954e44bafb7adf6383638ddb0d0ef88071c8))


### Bug Fixes

* **runner:** the enrolment script's secrets outlived it, and the owner pin did not ([e7bcc5e](https://github.com/pksorensen/pks-cli/commit/e7bcc5e7e9633f0bb6e8fa53771323339e895be0))

## [7.3.0](https://github.com/pksorensen/pks-cli/compare/v7.2.0...v7.3.0) (2026-09-04)


### Features

* **agentics:** sign in from the runner instead of sending the operator away ([99c5093](https://github.com/pksorensen/pks-cli/commit/99c5093863e2fcc8ee02f71dcb2dc8cd72fffc06))
* **browser:** pks browser recipe — kør en opskrift end to end uden model ([ca64d07](https://github.com/pksorensen/pks-cli/commit/ca64d0724fdb8c913b89ec033cea070c8580e365))


### Bug Fixes

* **agentics:** find the realm by asking, not by assuming keycloak.&lt;server&gt; ([b979904](https://github.com/pksorensen/pks-cli/commit/b979904c07648a2377bd8cf91994718b1167fddc))
* **runner:** clone a project whose repo has never been pushed to ([a4601e1](https://github.com/pksorensen/pks-cli/commit/a4601e12823019ae1d8cdf359ed8805ea7c5956c))
* **runner:** install claude in the fallback devcontainer, and pre-flight it ([cdef848](https://github.com/pksorensen/pks-cli/commit/cdef8487f84b85b4b767aafe51e962e5724d7b1b))
* **runner:** install ttyd in the fallback devcontainer ([8974dcd](https://github.com/pksorensen/pks-cli/commit/8974dcd63a7fa3d815d41ac12e87b795490797d0))
* **runner:** stol på jobbets workspace før claude når at spørge ([ac25c6e](https://github.com/pksorensen/pks-cli/commit/ac25c6eab352e6a28b50f6f6245cb636104f98d7))

## [7.2.0](https://github.com/pksorensen/pks-cli/compare/v7.1.0...v7.2.0) (2026-08-29)


### Features

* **aspire:** `pks aspire init` references the Declare package instead of copying it ([d06f7f0](https://github.com/pksorensen/pks-cli/commit/d06f7f0097b0eaa6cb966aed4b10e1d0071adadc))

## [7.1.0](https://github.com/pksorensen/pks-cli/compare/v7.0.3...v7.1.0) (2026-08-29)


### Features

* **expo:** add `pks expo allow` / `revoke` for already-registered repos ([6be8877](https://github.com/pksorensen/pks-cli/commit/6be8877b804211557aada67c58ae5d547afb8611))
* **expo:** vend the host's Expo token to release jobs over the runner socket ([2b383f4](https://github.com/pksorensen/pks-cli/commit/2b383f430c6b8de6c50bf8f97a938dc933b129fe))
* **runner:** scope a job's vault identity to its assembly-line station ([8c388bd](https://github.com/pksorensen/pks-cli/commit/8c388bd1c78b928714bc45b537e4992f51104f7d))
* **t3:** draft `pks t3 init` — a private T3 Code box on a VM ([5bfadb2](https://github.com/pksorensen/pks-cli/commit/5bfadb2d8d6e21e3d98a431fbfad718282c5f157))
* **t3:** finish the box without leaving the command ([ce2d991](https://github.com/pksorensen/pks-cli/commit/ce2d9912a6083e236ef449b3d1ad71bbe08c61ae))
* **t3:** let the operator choose which directory owns the login ([16edf37](https://github.com/pksorensen/pks-cli/commit/16edf37b38d9c5529874fff831d18e4215d3f039))


### Bug Fixes

* **github-runner:** back off at API limits ([b9371d8](https://github.com/pksorensen/pks-cli/commit/b9371d8624c5bda83e5c48bd26572f85951ceb9b))
* **hooks:** stop the test suite from writing real Claude Code settings ([5ee0ce3](https://github.com/pksorensen/pks-cli/commit/5ee0ce39c4456bf2c2a43f828a75d850638aac06))
* **runner:** keep injected files out of commits ([bc839cf](https://github.com/pksorensen/pks-cli/commit/bc839cf6857ee8080347a8a229b1c9259e373910))
* **runner:** name the Node-20 claude pin and give a local credential-seeding path ([c4c3342](https://github.com/pksorensen/pks-cli/commit/c4c33421e4f54c343702faac408b257334890f85))
* **runner:** route commit-back credentials explicitly ([a40c72b](https://github.com/pksorensen/pks-cli/commit/a40c72bb819853c881de9edcb307c2c65846fed3))
* **runner:** stop dispatching a job no runner will take, and clean up after it ([f8913ee](https://github.com/pksorensen/pks-cli/commit/f8913ee1fe1721408551a3b61dbbeb3257fe88fb))
* **ssh:** force LF on the stdin secret channel ([22869c9](https://github.com/pksorensen/pks-cli/commit/22869c9378f1f41cd67ed8a747a43207541db5ca))
* **t3:** ask for the client secret instead of reading it off the command line ([b2035ee](https://github.com/pksorensen/pks-cli/commit/b2035ee3f0d2e79a87601bfd31917a00715a9b15))
* **t3:** give codex the Foundry token, and stop the heredoc eating comments ([1f6fd12](https://github.com/pksorensen/pks-cli/commit/1f6fd12a9d8406661c428f5d71762b7ef5034ff7))
* **t3:** resolve the tenant from Graph, and let a failing bootstrap say so ([954f6cc](https://github.com/pksorensen/pks-cli/commit/954f6cc72e005050e474de633ac2592fbef00565))

## [7.0.3](https://github.com/pksorensen/pks-cli/compare/v7.0.2...v7.0.3) (2026-08-16)


### Bug Fixes

* **runner:** authenticate runner registration ([7fcd90e](https://github.com/pksorensen/pks-cli/commit/7fcd90e8e6116e8b07d3c3bb3f312eff2bfdd8e4))
* **runner:** stop reporting a wedged agent pane as completed/success ([f7b255f](https://github.com/pksorensen/pks-cli/commit/f7b255f1ddfd07dad1b4f83458e8175b360135fc))

## [7.0.2](https://github.com/pksorensen/pks-cli/compare/v7.0.1...v7.0.2) (2026-08-16)


### Bug Fixes

* **npm:** find the platform binary when npm nests it ([f8f4a81](https://github.com/pksorensen/pks-cli/commit/f8f4a81e002dcba2ad160180ec794955243cc112))

## [7.0.1](https://github.com/pksorensen/pks-cli/compare/v7.0.0...v7.0.1) (2026-08-16)


### Bug Fixes

* **runner:** let --no-prompt skip the first-time disclaimer too ([49996a9](https://github.com/pksorensen/pks-cli/commit/49996a9e422f750745c531fd4b84ac440b2e865b))

## [7.0.0](https://github.com/pksorensen/pks-cli/compare/v6.25.0...v7.0.0) (2026-08-16)


### ⚠ BREAKING CHANGES

* **runner:** `agentics runner start` no longer blocks. Anything that shells it out and expects to stay in the foreground — a systemd unit, a supervisor config, a tmux pane, a test that owns the process — wants `agentics runner run` now. The SSH handoff was updated in the same commit.
* **security:** `IConfigurationService.GetAsync` returns null for credential keys and `GetAllAsync` omits them. Services that use a credential take `ISecretResolver`; callers that only need presence use `HasSecretAsync`. `pks secrets list|status|delete|seed-home` is the new inspection surface — there is deliberately no export.

### Features

* **aspire:** pks aspire run — an AppHost declares its parameters, pks fills them ([68471e3](https://github.com/pksorensen/pks-cli/commit/68471e3583571b31d31edacd781f264f576ace4e))
* **entra:** pks entra app init — provision the identity, keep the secret ([71c1219](https://github.com/pksorensen/pks-cli/commit/71c12196258f34fcfbaadadab5e47aa94a56592f))
* **entra:** store a registration somebody else made, or one nobody stores ([301951b](https://github.com/pksorensen/pks-cli/commit/301951bda18e789286ba57af371a991d06d38eb1))
* **nvidia:** add nvidia init, status and proxy; share the proxy server ([49098b7](https://github.com/pksorensen/pks-cli/commit/49098b7769ddaf1238d9a7e68d65a8982655250a))
* **openrouter:** add openrouter init, status and proxy ([da0c044](https://github.com/pksorensen/pks-cli/commit/da0c04401b38c314f27806e9f012c4537ca05c65))
* **runner:** run ALP agents as the devcontainer's own user and fail loudly ([e4d1af2](https://github.com/pksorensen/pks-cli/commit/e4d1af24ac3297289b13eedcf7b742d1568f19fa))
* **runner:** split runner run (foreground) from runner start (background) ([a3fdbfa](https://github.com/pksorensen/pks-cli/commit/a3fdbfa506d4e7454219b1431d469cbfc45ba515))
* **security:** add SecretValue so credentials cannot become strings by accident ([2c23f5e](https://github.com/pksorensen/pks-cli/commit/2c23f5e282faf8809ba41ca574ad1151f0fce777))
* **security:** quarantine credentials behind a write-only store ([d294053](https://github.com/pksorensen/pks-cli/commit/d294053c04bfe0762556188525602199f3b42ca2))


### Bug Fixes

* **aspire:** declare in Development so user secrets are visible ([9581a1a](https://github.com/pksorensen/pks-cli/commit/9581a1ad179e009b268bd7ad171cc84126e68b60))
* **aspire:** let an AppHost declare nothing without failing ([d56220c](https://github.com/pksorensen/pks-cli/commit/d56220c4c95d19407e4ffe9c191d9fba21d2c467))
* **aspire:** stop shipping PksDeclare.cs as a Czech satellite resource ([bd3e842](https://github.com/pksorensen/pks-cli/commit/bd3e842a45e4256a321227916dcad0ef246810ae))
* **codex:** land the tool-description normalizer its tests already assert ([58edb66](https://github.com/pksorensen/pks-cli/commit/58edb66c61c51af8a721c9fce3205cc492f3377b))
* **entra:** look an alias up the way it was stored ([3f7bd62](https://github.com/pksorensen/pks-cli/commit/3f7bd62d1456f2a4b4eb3db950de10f7372af86e))
* **runner:** put the job directory and CLAUDE_CONFIG_DIR where the agent can reach them ([b538a4a](https://github.com/pksorensen/pks-cli/commit/b538a4a00fa9e76afd2ffcff18a748dfd7f3c95c))
* **security:** make the secret resolver required so no test can read the real store ([39801b3](https://github.com/pksorensen/pks-cli/commit/39801b3b5004fdae117040b4e67d8c3e20747e70))
* **security:** migrate legacy plaintext before the secrets surface reads the store ([3c8d2e4](https://github.com/pksorensen/pks-cli/commit/3c8d2e42eb7e8be02b270e38cb9278c66491a7b9))

## [6.25.0](https://github.com/pksorensen/pks-cli/compare/v6.24.0...v6.25.0) (2026-08-12)


### Features

* **loganalytics:** query a Log Analytics workspace with raw KQL ([7e2b317](https://github.com/pksorensen/pks-cli/commit/7e2b31740f4b7b4dcf9d64b3739b9a7b8d7f38a5))


### Bug Fixes

* **runner:** show what the daemon is actually doing, and stop starving jobs ([08d9702](https://github.com/pksorensen/pks-cli/commit/08d970237334338f2ceffacd0be6e7baa1cfb206))
* **runner:** work under the container user's home, not the RAM-backed /tmp ([e652daa](https://github.com/pksorensen/pks-cli/commit/e652daa9ec6feb06e747a7d0297ccb949dc0ec1d))

## [6.24.0](https://github.com/pksorensen/pks-cli/compare/v6.23.0...v6.24.0) (2026-08-08)


### Features

* **brain:** device login, docker-volume rescue and resumable push ([c934187](https://github.com/pksorensen/pks-cli/commit/c93418755cedacfcc989b61921f956a202198d20))


### Bug Fixes

* **codex:** retry transparently before first output in the Foundry passthrough ([51c3710](https://github.com/pksorensen/pks-cli/commit/51c3710f0791964020bd4f431ec60642454cacdb))

## [6.23.0](https://github.com/pksorensen/pks-cli/compare/v6.22.0...v6.23.0) (2026-08-06)


### Features

* **brain:** push sealed chunks to a receiver and run it daily ([f9a53e9](https://github.com/pksorensen/pks-cli/commit/f9a53e9d33241be3c3afa0ec27cb27a142c01ea5))
* **brain:** read Claude, Codex and opencode through one ASF pipeline ([7c94ae4](https://github.com/pksorensen/pks-cli/commit/7c94ae4886d2f76921426fd7aa2aaf3719a0f5a3))
* **brain:** seal sessions into hash-addressed chunks and blobs ([1aa2e62](https://github.com/pksorensen/pks-cli/commit/1aa2e621bef46ed29bb5827ac7f776d7f0ee46a6))
* **storage:** delete files behind a scoped, single-use consent grant ([d184095](https://github.com/pksorensen/pks-cli/commit/d184095d1dc5de404a735bcc63cf81292410f1ec))


### Bug Fixes

* **storage:** keep long syncs alive and resumable ([f7e57a2](https://github.com/pksorensen/pks-cli/commit/f7e57a25b4995ab26ee4b098a47b318f6d7f5548))

## [6.22.0](https://github.com/pksorensen/pks-cli/compare/v6.21.0...v6.22.0) (2026-08-04)


### Features

* **opencode:** add Moonshot provider resolution ([57d0e98](https://github.com/pksorensen/pks-cli/commit/57d0e98c80c902ee8abfd879611516cbc2560666))
* **opencode:** launch Scaleway serverless models ([34fb545](https://github.com/pksorensen/pks-cli/commit/34fb545f308add519ab7eeee24412fe9a55ef1b6))


### Bug Fixes

* **config:** preserve concurrent credential writes ([0d8f094](https://github.com/pksorensen/pks-cli/commit/0d8f0942a4b585fb746eae83e66946ccc50cb0d0))

## [6.21.0](https://github.com/pksorensen/pks-cli/compare/v6.20.1...v6.21.0) (2026-07-19)


### Features

* **agentics:** honest runner capabilities, config flow and SSH handoff ([9f2be81](https://github.com/pksorensen/pks-cli/commit/9f2be81e5ad451a6729c405d4611de6be8b92aac))
* **brain:** add `brain conversation` exporter and project-shared skill init ([30644b5](https://github.com/pksorensen/pks-cli/commit/30644b5bb16bbb8eb3d4f92a68e6140f1aa42f3f))


### Bug Fixes

* **claude:** parse on-the-hour /usage reset times ([dd2b80d](https://github.com/pksorensen/pks-cli/commit/dd2b80dcaef6bcf86caf469d608ee2f61dfc41a0))

## [6.20.1](https://github.com/pksorensen/pks-cli/compare/v6.20.0...v6.20.1) (2026-07-17)


### Bug Fixes

* **ci:** authenticate tool-docs publish with GitHub OIDC ([81399f1](https://github.com/pksorensen/pks-cli/commit/81399f10ead4713426cd1f551b6e647bc1fc2f05))

## [6.20.0](https://github.com/pksorensen/pks-cli/compare/v6.19.0...v6.20.0) (2026-07-16)


### Features

* Implement usage panel parser and tmux driver for Claude Code ([d5e85f9](https://github.com/pksorensen/pks-cli/commit/d5e85f931ebf19e097ea371a696d111ab4d72b70))
* Implement VM stop command and enhance Scaleway VM destruction process ([8ea8267](https://github.com/pksorensen/pks-cli/commit/8ea82678ecd3ae5377bee81f4151186729449bca))
* **persona:** add session management for persona scoring with session sidecar support ([6ec1999](https://github.com/pksorensen/pks-cli/commit/6ec19996cfbc6d416b638325682e8e58c682cc8b))
* **runner:** add chat-session:v1 and chat-llm:v1 capabilities ([7231d20](https://github.com/pksorensen/pks-cli/commit/7231d20c1432642446cb084d6b50b5a09677a77a))

## [6.19.0](https://github.com/pksorensen/pks-cli/compare/v6.18.0...v6.19.0) (2026-06-24)


### Features

* **brain:** add --foundry and --agent flags to pks brain extract ([56d4714](https://github.com/pksorensen/pks-cli/commit/56d4714993e1f7fa5d86b5baf6025fe2c39e349b))

## [6.18.0](https://github.com/pksorensen/pks-cli/compare/v6.17.0...v6.18.0) (2026-06-21)


### Features

* **brain:** tag context-compaction summaries in ingest ([549b93d](https://github.com/pksorensen/pks-cli/commit/549b93df6f51b58b8c886d2ae3b7fdc2153f0819))

## [6.17.0](https://github.com/pksorensen/pks-cli/compare/v6.16.0...v6.17.0) (2026-06-09)


### Features

* **agent:** non-interactive register (name/role/provider args) + fix MCP wire ([be03eec](https://github.com/pksorensen/pks-cli/commit/be03eeccad1063cb48556a952d3b5e9d8285d664))
* **agent:** pks share init + pks agent register (provider abstraction) ([e69efb7](https://github.com/pksorensen/pks-cli/commit/e69efb7308412acbb970f5fe8c7a15ff8fc7be21))
* **cert:** add pks cert + pks sign for stable code-signing ([ef119bb](https://github.com/pksorensen/pks-cli/commit/ef119bbc0bc3e1040d6156f7a2c8912c3f69711e))


### Bug Fixes

* **agent:** pks agent register no longer runs 'claude mcp add' ([36ff231](https://github.com/pksorensen/pks-cli/commit/36ff2317951a5675126701d9473a53338309b148))
* **agent:** restore `pks agent "<prompt>"` after branch refactor ([d257275](https://github.com/pksorensen/pks-cli/commit/d2572758620f4f5bbcb392741a5922b57d143253))

## [6.16.0](https://github.com/pksorensen/pks-cli/compare/v6.15.0...v6.16.0) (2026-06-06)


### Features

* **codex:** run native Codex CLI against Azure AI Foundry ([e114913](https://github.com/pksorensen/pks-cli/commit/e114913683c5511ec798eed13b631681e389862f))
* **runner:** materialize .agentics/specs files into station worktrees ([0f53d34](https://github.com/pksorensen/pks-cli/commit/0f53d34600989786709e88bd3624453a80d477f3))
* **ssh:** add 'pks ssh run' (non-interactive, stdin-forwarding) and 'pks ssh copy' ([a3cf946](https://github.com/pksorensen/pks-cli/commit/a3cf9464b4714d4ec34e373c86d3fff2106831fb))
* **ssh:** pks-held SSH key with 2FA-gated connect ([2230911](https://github.com/pksorensen/pks-cli/commit/223091140f2241956c3dfc2e7d22df3850081297))


### Bug Fixes

* **agent:** resolve azure-openai endpoint from Foundry creds ([e3ccf70](https://github.com/pksorensen/pks-cli/commit/e3ccf705fb9f23ef4537c060c4f56f55f86c1421))
* **image:** use 2025 preview api-version for gpt-image edits ([3144248](https://github.com/pksorensen/pks-cli/commit/314424816c60c408352b34a5c87d173a238b3a29))

## [6.15.0](https://github.com/pksorensen/pks-cli/compare/v6.14.0...v6.15.0) (2026-06-03)


### Features

* **agent:** port multi-provider coding-agent loop with file-system tools ([f0c211e](https://github.com/pksorensen/pks-cli/commit/f0c211e144d932e46508c8a613f365ba4059ae1c))
* **brain:** wire commit-planner to firehose graph ([df5fd71](https://github.com/pksorensen/pks-cli/commit/df5fd718f8140675900a9196cd0da8a97d216276))
* **claude:** add `pks claude codex` — run Claude Code on Foundry Codex/GPT-5.x ([b2684a4](https://github.com/pksorensen/pks-cli/commit/b2684a4eb7bfe8ad6038d279822a78a645ec62ae))
* **claude:** run Claude Code on Scaleway/Mistral/Qwen via translating proxy ([7da571b](https://github.com/pksorensen/pks-cli/commit/7da571bb7c7d12032bd2f1bd69a999d9277a5794))
* **image:** add Azure Foundry provider, route by --model ([13cdc2a](https://github.com/pksorensen/pks-cli/commit/13cdc2ada3b53992ae9675a7f3618d25f010b522))
* **persona:** add reader-persona rubric scoring with per-model sidecars ([e7a9a1e](https://github.com/pksorensen/pks-cli/commit/e7a9a1e61a31f54c89dd18e85e13f3fd4d22db4f))
* **security:** two-factor consent gate for billable cloud actions ([eb32d74](https://github.com/pksorensen/pks-cli/commit/eb32d74b46cb10d2da12b4e6f02a52c537a97191))
* **vm:** add Scaleway GPU provider and cloud-agnostic VM abstraction ([85fa4ac](https://github.com/pksorensen/pks-cli/commit/85fa4ac625b69b6e17ff946c16b4cbf965e72d44))
* **vm:** add Tailscale integration to join VMs to your tailnet ([60a548f](https://github.com/pksorensen/pks-cli/commit/60a548fcdc2f7ed3ed5f8a4b3e3d083b3c6fde6d))
* **voice:** SSML neural-voice TTS + audio-reactive video + transcribe command ([c45ab3f](https://github.com/pksorensen/pks-cli/commit/c45ab3fc58ceec6c8b8eab03b3a448ce49ccbc4f))
* **writing:** add calques (loan-translation) profile dimension ([7481c1c](https://github.com/pksorensen/pks-cli/commit/7481c1cfd2299452926efd745268049ffcba6930))
* **writing:** add naturalness review loop with learning patterns store ([f37d150](https://github.com/pksorensen/pks-cli/commit/f37d15054f7b565528ab08449b73808c1bfd4122))
* **writing:** multi-critic naturalness review with per-critic sidecars and merge ([460cd45](https://github.com/pksorensen/pks-cli/commit/460cd459946d54939e944c9ba7da94d891c5d915))


### Bug Fixes

* **claude:** dedup usage cost by request and message id ([d8bba3d](https://github.com/pksorensen/pks-cli/commit/d8bba3d2d7abe6b028bf4f8226cbbad0296059fd))
* **foundry:** share access token across processes to survive parallel batches ([a8ba053](https://github.com/pksorensen/pks-cli/commit/a8ba0531b69cbd80ad3d90a47ab0133977138e47))
* **persona:** require rationale explicitly in the scoring prompt ([02ff44a](https://github.com/pksorensen/pks-cli/commit/02ff44a077be9e1ebca754f237ecdee8f9778855))
* **writing:** merge naturalness candidates by line, reconciling originals ([d1c6778](https://github.com/pksorensen/pks-cli/commit/d1c67781e5bb6532ad30ade711880975c70c3952))

## [6.14.0](https://github.com/pksorensen/pks-cli/compare/v6.13.0...v6.14.0) (2026-05-25)


### Features

* **agentics:** OtlpProxy diagnostics + runner hardening (paths, git-proxy reuse, mem cap) ([6e8b89e](https://github.com/pksorensen/pks-cli/commit/6e8b89e0bd3781a4c16ee2362d06e1eaa8bd1acb))
* **brain:** add `pks brain commit-plan` for session-grouped commit planning ([8f71fc8](https://github.com/pksorensen/pks-cli/commit/8f71fc813d9621e1d750d3be9df10cd0d2c88320))
* **brain:** add `pks brain scan filepath` for session graph backwatch ([69d5909](https://github.com/pksorensen/pks-cli/commit/69d590959d58bdf9958361a18a2bb16c761257b7))
* **brain:** commit-plan --include-prompts + last-edit-author heuristic ([af88968](https://github.com/pksorensen/pks-cli/commit/af889683dec064a58c932ff3d4bbeefcf6291de0))
* **devcontainer:** cap spawned-container memory to prevent host crashes ([64486de](https://github.com/pksorensen/pks-cli/commit/64486de12a5e9e1dbdfbaea4049a38c4bb694824))
* **foundry:** emit OpenTelemetry spans from FoundryInitCommand ([6c4caa8](https://github.com/pksorensen/pks-cli/commit/6c4caa8d4f27df6ffed64700e9802e59ccf384c8))
* **foundry:** enhance FoundryTokenCommand with output redirection and clipboard copy functionality ([5f38275](https://github.com/pksorensen/pks-cli/commit/5f38275de662017312adfe79abbdbdebcf8d71ac))
* **git-proxy:** accept empty bearer tokens for auth-less public upstreams ([74b838a](https://github.com/pksorensen/pks-cli/commit/74b838a7c86ad0b6a8540aecb3aa04c62ee58d3c))
* **registry-login:** add mount-layer diagnostics for credential socket ([cf10d52](https://github.com/pksorensen/pks-cli/commit/cf10d5227d8eacee22e00c94a907d00ded1eacc5))
* **registry-login:** enhance error handling and diagnostics for credential socket ([a8adb0c](https://github.com/pksorensen/pks-cli/commit/a8adb0c0a8c11346d8155caca07bb894d273d733))
* **writing:** add `pks writing` for Danish-first profile-aware critique ([f8b5b1b](https://github.com/pksorensen/pks-cli/commit/f8b5b1b7a01526ba6eb6d39c423ee54b9ba6697d))


### Bug Fixes

* **runner:** resolve latest GitHub Actions runner at install time ([e08965b](https://github.com/pksorensen/pks-cli/commit/e08965bb1e96cd59340e5cef2b2d0d6d75f2fe6e))

## [6.13.0](https://github.com/pksorensen/pks-cli/compare/v6.12.0...v6.13.0) (2026-05-18)


### Features

* Add Azure Billing and Model Management Services ([2c04bb9](https://github.com/pksorensen/pks-cli/commit/2c04bb96c43178413ada0ac0ac7f81fcb66a062f))
* Add CopyFileToContainerAsync method to DevcontainerSpawnerService ([10f3bb9](https://github.com/pksorensen/pks-cli/commit/10f3bb929b6cb65ea4f37da5655503154e7663d5))
* **brain:** add `pks brain` command suite for session knowledge extraction ([ee021f6](https://github.com/pksorensen/pks-cli/commit/ee021f6eaaa7bc43df3b530eb9a3f55a9cdc2d47))
* **exec:** add PksExecCommand for executing tools with automatic provider/model configuration ([6ed4149](https://github.com/pksorensen/pks-cli/commit/6ed4149fef4cb2f72817dbfb9ed0c5f55347f938))

## [6.12.0](https://github.com/pksorensen/pks-cli/compare/v6.11.0...v6.12.0) (2026-05-06)


### Features

* Add rsync backup command for Claude ([e03fb61](https://github.com/pksorensen/pks-cli/commit/e03fb61e1a634cd116f7c450ce443db24b9ed09b))
* **claude:** add session metadata parsing and usage overview rendering ([bd57969](https://github.com/pksorensen/pks-cli/commit/bd579696e77be43deec7fd61f7e51e50e2ad5f9e))
* **spawner:** log cloned commit SHA in progress message ([100fe0d](https://github.com/pksorensen/pks-cli/commit/100fe0ddae54a59fcf0bca462b16a60c0a1e8cc4))
* **vibecast:** pass AGENTIC_SERVER via docker exec env, update build-local.sh ([183df1e](https://github.com/pksorensen/pks-cli/commit/183df1e6464dbf8238cea4572c318e70307ce984))
* **vibegame:** add VibecastGameCommand and convert vibecast to branch ([e2bd3af](https://github.com/pksorensen/pks-cli/commit/e2bd3af0b0721233b34f6901ad25fa5cd773d2cc))


### Bug Fixes

* always issue PKS_TOKEN regardless of Coolify registration ([297bdee](https://github.com/pksorensen/pks-cli/commit/297bdee48f574c4724ddf50086998681e97c18d5))
* **devcontainer:** surface scp errors and fall back to CWD on bad project path ([6eb8484](https://github.com/pksorensen/pks-cli/commit/6eb84842a9119cd9cbc9e186eb4380f6e3e6f03f))

## [6.11.0](https://github.com/pksorensen/pks-cli/compare/v6.10.1...v6.11.0) (2026-05-04)


### Features

* **claude:** Foundry launch mode with real MSI token server for devcontainer auth ([2f48190](https://github.com/pksorensen/pks-cli/commit/2f48190c7ef27dc8de3ee935b12cb921d40c854e))
* **cli:** add Claude marketplace POCOs, interfaces, and services ([ce8e198](https://github.com/pksorensen/pks-cli/commit/ce8e198b2577dcb2a6ebdc8355896ae85f039a90))
* **cli:** add ClaudeSpawnCommand — plain claude in devcontainer without vibecast ([35ec30c](https://github.com/pksorensen/pks-cli/commit/35ec30ce2a1aa2bc61e33a5464c654dd6a4ae77e))
* **cli:** add ClaudeUsageCommand — cost-per-day chart from JSONL sessions ([6bcb756](https://github.com/pksorensen/pks-cli/commit/6bcb75664389efd00dc292264aa940aeb1dfa5ab))
* **cli:** add pks claude marketplace commands ([7b272f6](https://github.com/pksorensen/pks-cli/commit/7b272f654b690ccdfb64988edbfc0c7f1058547b))
* **cli:** add pks vm destroy with cascade ARM REST delete ([c0cb583](https://github.com/pksorensen/pks-cli/commit/c0cb583b21832252faf8251c69868bd04209781c))
* **cli:** add pks vm status with interactive picker and action menu ([9fa74c1](https://github.com/pksorensen/pks-cli/commit/9fa74c143b3a42754945a709df99c30b565080e6))
* **cli:** extract SshExecutor for one-shot remote command execution ([661c133](https://github.com/pksorensen/pks-cli/commit/661c1330925af690c8774f485439ce297758ae44))
* **cli:** move marketplace commands to top-level namespace and expand usage stats ([88fc2b9](https://github.com/pksorensen/pks-cli/commit/88fc2b9df71add70bd90b7e1ad0590e338cdfe12))
* **cli:** persist OS disk size on VM record + interactive prompt in vm init ([55e76a5](https://github.com/pksorensen/pks-cli/commit/55e76a5aeed9a7fb4e8b8e8dbb629365f9c1c645))
* **cli:** register Claude marketplace services and commands in DI ([a039baa](https://github.com/pksorensen/pks-cli/commit/a039baa832484c20a9c5461550e1886cd254174a))
* **cli:** register ClaudeUsageCommand in claude branch ([5e5c3e5](https://github.com/pksorensen/pks-cli/commit/5e5c3e599f7424165b5a2cbeb5ed36c6f64d3ae0))
* **cli:** show disk usage column and inspect drill-down in vm list ([7c57fcb](https://github.com/pksorensen/pks-cli/commit/7c57fcb55c9eec1ad7dd930e5d45443eac8d67cc))
* **cli:** wire ClaudeSpawnCommand as default pks claude command ([8a5f5a4](https://github.com/pksorensen/pks-cli/commit/8a5f5a4547d4a44661f96ace1da636fd8d14f48f))
* **cli:** wire managed-settings mount into devcontainer spawn pipeline ([4dbc536](https://github.com/pksorensen/pks-cli/commit/4dbc536beb4039d635d968e380b243cc1d4ee319))
* **devcontainer:** spawn new VM option, azure init chaining, and marketplace injection ([f5ff454](https://github.com/pksorensen/pks-cli/commit/f5ff45453e27597bf1dc305321d02271f0027afc))
* **foundry:** multi-select Claude deployments and store optional API key ([8807e3a](https://github.com/pksorensen/pks-cli/commit/8807e3accd38e67d27e311b22e404aa5348fde8c))
* **promptwall:** add project picker and --pick-project flag ([1b5e2b7](https://github.com/pksorensen/pks-cli/commit/1b5e2b7404b008883ba3f3c2dc0e7f0a362bca9d))
* **promptwall:** paginate long prompts into a series of images ([45a4c02](https://github.com/pksorensen/pks-cli/commit/45a4c02f93014aff9f45b9429a2b59268aa68daa))
* **promptwall:** stream sessions by mtime to skip unparsed work ([7a52450](https://github.com/pksorensen/pks-cli/commit/7a5245068fa10d183f4ec5779980209b9fb5bbd5))
* **vm:** live SKU availability with pricing, disk size prompt, VNet/SSH cleanup on destroy ([eba68c9](https://github.com/pksorensen/pks-cli/commit/eba68c90298d6e54997fb20afd45d9a9e08719b0))


### Bug Fixes

* **cli:** drop unsupported ',readonly' from managed-settings devcontainer mount ([e2a2916](https://github.com/pksorensen/pks-cli/commit/e2a29160f09b226dbcdbf436896e7a3e6aaa3d07))
* **cli:** read marketplace.json `name` field (not `id`) and reject empty names ([15c271f](https://github.com/pksorensen/pks-cli/commit/15c271f1269f1bf5ccca035b42262c2c9c27b190))
* **cli:** use CommandSettings branch type so ClaudeSpawnCommand can be default ([4303a7b](https://github.com/pksorensen/pks-cli/commit/4303a7bcd2e0eb581d4083106d14d941b56419ea))
* **cli:** vm status action menu uses arrow-key SelectionPrompt ([da3ced2](https://github.com/pksorensen/pks-cli/commit/da3ced2a9127c832e529ae68c278039ffe6d699a))
* **promptwall:** show project picker by default when multiple projects exist ([5dd2579](https://github.com/pksorensen/pks-cli/commit/5dd25796bea3c8d655b2841479e8fb2f74981a86))

## [6.10.1](https://github.com/pksorensen/pks-cli/compare/v6.10.0...v6.10.1) (2026-05-03)


### Bug Fixes

* **cli:** propagate refreshed runner token to GitHubActionsService ([3f4169a](https://github.com/pksorensen/pks-cli/commit/3f4169ac4c3924f440df432da9f99f5c9f8f9d14))
* **promptwall:** drop synthetic Claude Code prompt injections ([f2a95b5](https://github.com/pksorensen/pks-cli/commit/f2a95b5903b122efda7a4dd2213264ff49a6f05b))

## [6.10.0](https://github.com/pksorensen/pks-cli/compare/v6.9.0...v6.10.0) (2026-05-02)


### Features

* **cli:** add `pks promptwall` command ([#106](https://github.com/pksorensen/pks-cli/issues/106)) ([2705a37](https://github.com/pksorensen/pks-cli/commit/2705a37b46db79affa353bfef00d307eb2616247))
* Update DevcontainerSpawnCommand to include Azure services in remote tests ([2bb2946](https://github.com/pksorensen/pks-cli/commit/2bb2946188ee66b0cfede21a20a5d4ceb52dd3b7))


### Bug Fixes

* **cli:** use PR base branch for Coolify lookup on pull_request events ([5e2d45b](https://github.com/pksorensen/pks-cli/commit/5e2d45b76c685fbc9d280e3f1bb8f4b86035f673))
* github oicd flow for task submit ([dfeb20a](https://github.com/pksorensen/pks-cli/commit/dfeb20a9ae219da6c4f231f8264a45bf35436910))
* resolve merge conflict in DevcontainerSpawnRemoteTests ([4eefdfd](https://github.com/pksorensen/pks-cli/commit/4eefdfdccac0b49a189b9854c6ec1e70de94cf5f))

## [6.9.0](https://github.com/pksorensen/pks-cli/compare/v6.8.1...v6.9.0) (2026-05-01)


### Features

* confluence, appinsights fixes ([ccb1b67](https://github.com/pksorensen/pks-cli/commit/ccb1b67a53298adc84590ff2f52d2de853f291a8))
* Enhance AgenticsProxy to support external socket directories ([4bfb5b3](https://github.com/pksorensen/pks-cli/commit/4bfb5b3ae8bee3a139b9f1a27fae84b3eff4214e))
* Enhance build-local.sh and DevcontainerSpawnCommand for improved Docker checks and remote devcontainer management ([4bc354d](https://github.com/pksorensen/pks-cli/commit/4bc354d8fb3647486b298a5d6b6f6b3d3afb2adf))
* Implement AgenticsRunnerCleanupCommand for orphan container management ([4bfb5b3](https://github.com/pksorensen/pks-cli/commit/4bfb5b3ae8bee3a139b9f1a27fae84b3eff4214e))
* Introduce Devcontainer template rendering service ([4bfb5b3](https://github.com/pksorensen/pks-cli/commit/4bfb5b3ae8bee3a139b9f1a27fae84b3eff4214e))
* **proxy:** add AgenticsProxy with Unix socket forwarding for spawn-mode jobs ([26e4132](https://github.com/pksorensen/pks-cli/commit/26e41326ead02936acf687aae6d09dbb146a224f))
* **runner:** propagate subagentPromptAppendix as SUBAGENT_PROMPT_SUFFIX_FILE ([7b9cd0e](https://github.com/pksorensen/pks-cli/commit/7b9cd0edb3a34b7cff969aa6570d09d9bee87055))


### Bug Fixes

* **packaging:** include dotfiles in NuGet tool package ([09ea2cc](https://github.com/pksorensen/pks-cli/commit/09ea2cc1a9b3f9af19f9fc2e18511c1276b388bf))
* pks report --bug ([7f35281](https://github.com/pksorensen/pks-cli/commit/7f3528136d2b9d513d7c7c1b9a250df37305286e))
* **runner:** harden pkill guidance in in-process job prompt ([3ea6dcc](https://github.com/pksorensen/pks-cli/commit/3ea6dccb75cd9c4758e23ea0e633f594d285897b))
* Update devcontainer configuration generation logic ([4bfb5b3](https://github.com/pksorensen/pks-cli/commit/4bfb5b3ae8bee3a139b9f1a27fae84b3eff4214e))
* Update project file for vibecast embedding options ([4bfb5b3](https://github.com/pksorensen/pks-cli/commit/4bfb5b3ae8bee3a139b9f1a27fae84b3eff4214e))

## [6.8.1](https://github.com/pksorensen/pks-cli/compare/v6.8.0...v6.8.1) (2026-04-22)


### Bug Fixes

* **ci:** correct release-please output key for CLI package ([a452b73](https://github.com/pksorensen/pks-cli/commit/a452b73a6cf45929d3060ff33487753e6d9416b8))

## [6.8.0](https://github.com/pksorensen/pks-cli/compare/v6.7.1...v6.8.0) (2026-04-22)


### Features

* add pks foundry proxy and pks tts commands ([bebdb84](https://github.com/pksorensen/pks-cli/commit/bebdb847b43820cf3537145fbf55bb83f38f3149))
* added confluence commands ([3dae75f](https://github.com/pksorensen/pks-cli/commit/3dae75f779d0a25c8a525452deb2d909de55e820))
* added fileshare, storage, firecracher, otel support ([50e2321](https://github.com/pksorensen/pks-cli/commit/50e23216d7a77fc4feb095f9186a0688ea447521))
* **agentics:** add support for broadcastId and sessionId in job processing ([ab0a579](https://github.com/pksorensen/pks-cli/commit/ab0a579a42d420c02a9d405666fef151810577d9))
* **appinsights:** redesign init to use Azure subscription discovery via PKCE auth ([bdcdd5c](https://github.com/pksorensen/pks-cli/commit/bdcdd5c232950afba8b129be869351e89d69f0a7))
* Enhance GitHub integration with authentication and task management ([ced345c](https://github.com/pksorensen/pks-cli/commit/ced345ccf8cd7b3b2e31409b04dfc9e15ca90519))
* **hooks:** add PostCompact hook for enhanced integration ([d92d35a](https://github.com/pksorensen/pks-cli/commit/d92d35a009150ebd4f8dd1de224f7e5c8bebfb5a))
* Implement Microsoft Graph Email Export Service ([ef04cd3](https://github.com/pksorensen/pks-cli/commit/ef04cd3809211136e6e8b27d912ccce05796c6e1))
* **jira:** enhance issue fetching with parallel processing and throttling ([c5a4bf7](https://github.com/pksorensen/pks-cli/commit/c5a4bf7c5d875f4650ad842ac26169d1da47f7c6))
* **jira:** enhance pagination handling for Jira Cloud integration using nextPageToken ([54a8131](https://github.com/pksorensen/pks-cli/commit/54a8131613a2394b6325a00abd175a063c162f05))
* parallel download ([144629b](https://github.com/pksorensen/pks-cli/commit/144629b2a0159ef42c6393cdbefadeb50cd4b109))
* **runner:** implement lightweight OTLP HTTP broadcast proxy for job telemetry ([d13a702](https://github.com/pksorensen/pks-cli/commit/d13a70277d99db65e9cc9e7efba4e79bb515e137))
* **runner:** update runner start command, devcontainer spawner, and project file ([04f075c](https://github.com/pksorensen/pks-cli/commit/04f075c3977bdf3123ea1459667480f4e0c96d03))
* **storage:** added filtering support ([9e59451](https://github.com/pksorensen/pks-cli/commit/9e594515c43f1a691bb3c1dbbd100f1ceb2891e3))


### Bug Fixes

* **appinsights:** init triggers PKCE auth itself instead of requiring pks foundry init ([86dfe0a](https://github.com/pksorensen/pks-cli/commit/86dfe0aa7939f2d5b2e062cf0bf5c30bebf583de))
* **appinsights:** show resource group in selection prompt and remove Status spinner ([c8ce25a](https://github.com/pksorensen/pks-cli/commit/c8ce25a5b848b5369f6080d73ad5c5ddbd0a258b))
* auth on appinsights ([144629b](https://github.com/pksorensen/pks-cli/commit/144629b2a0159ef42c6393cdbefadeb50cd4b109))
* improve Jira issue pagination handling and add related tests ([a252818](https://github.com/pksorensen/pks-cli/commit/a252818b610ff2ed6381cb347bdf12b842ad0456))
* **otel:** parse arbitrary Nh/Nd/Nm durations and add --verbose debug flag ([301ec39](https://github.com/pksorensen/pks-cli/commit/301ec39ec07a0985c804c1aa25c6a2382a9c633c))
* **proxy:** use raw header indexer for Authorization check to avoid typed accessor quirks ([2c2b1de](https://github.com/pksorensen/pks-cli/commit/2c2b1de72a3eea6c40b9ca6a7843868bb5154d69))
* **tts:** use cognitiveservices.azure.com endpoint and default to tts-hd deployment ([c4d1e6f](https://github.com/pksorensen/pks-cli/commit/c4d1e6f9e62b821f6f7252ad0ca00312fd539d80))

## [6.7.1](https://github.com/pksorensen/pks-cli/compare/v6.7.0...v6.7.1) (2026-04-04)


### Bug Fixes

* add include-paths to pks-cli configuration in release-please ([5de0584](https://github.com/pksorensen/pks-cli/commit/5de0584585ea2441c3c4ebaa63795ef284b6b4d4))
* rename package scope from @pks-cli/pks to @pks-cli/cli across the project ([fd3f902](https://github.com/pksorensen/pks-cli/commit/fd3f90251dff676d72a9657eaed7e3961223fc8b))
* update preview versioning to count commits since last release tag ([ec985f9](https://github.com/pksorensen/pks-cli/commit/ec985f95b68f3ee9e6d8ad008ce193ab4c8ba30d))

## [6.7.0](https://github.com/pksorensen/pks-cli/compare/v6.6.0...v6.7.0) (2026-04-03)


### Features

* **agentics:** add command to submit tasks to Assembly Lines from CI/CD pipelines ([94d43e8](https://github.com/pksorensen/pks-cli/commit/94d43e8c5aeb1e8a50b0f339b5142d60fdc7ab92))
* **auth:** enhance token refresh logic for GitHub authentication ([f4f22b8](https://github.com/pksorensen/pks-cli/commit/f4f22b893e145c0fcde67cf4292966ff9ac5cfbf))
* **google:** add Google AI service and commands for API key management and image generation ([b116b07](https://github.com/pksorensen/pks-cli/commit/b116b07ab07cae0f6cfe6b0939f758635d88de7a))

## [6.6.0](https://github.com/pksorensen/pks-cli/compare/v6.5.2...v6.6.0) (2026-04-02)


### Features

* Add SSH target management commands and services ([1ef4f4c](https://github.com/pksorensen/pks-cli/commit/1ef4f4c40a48e718746bbada0120dd05f7f83d11))


### Bug Fixes

* remove 'force' parameter from Coolify deployment webhook URL ([5437292](https://github.com/pksorensen/pks-cli/commit/543729253c8ef70cf04115e62a46e15c9a09c0c6))
* **runner:** mount credential socket directory correctly in devcontainers ([46028c6](https://github.com/pksorensen/pks-cli/commit/46028c614f9a6daec831331d274b63bc8161d0bf))

## [6.5.2](https://github.com/pksorensen/pks-cli/compare/v6.5.1...v6.5.2) (2026-03-29)


### Bug Fixes

* add AGENTICS_JOB_MODE environment variable to process start command ([d399e33](https://github.com/pksorensen/pks-cli/commit/d399e337af8e2b9b0fe5cdfe3205068dd4784345))

## [6.5.1](https://github.com/pksorensen/pks-cli/compare/v6.5.0...v6.5.1) (2026-03-29)


### Bug Fixes

* add missing slash in activity URL for idle detection ([4652bbd](https://github.com/pksorensen/pks-cli/commit/4652bbdab3c3b64034deda0bb6315e2dd4e54de8))
* wrap environment variable values in quotes for consistency ([dd20e53](https://github.com/pksorensen/pks-cli/commit/dd20e5355813f9073255cd9e096d2e55eb2b2099))

## [6.5.0](https://github.com/pksorensen/pks-cli/compare/v6.4.0...v6.5.0) (2026-03-29)


### Features

* add git user configuration options for devcontainer ([dc3210f](https://github.com/pksorensen/pks-cli/commit/dc3210f2ecda3838c33d9fb30d8b62238da40656))

## [6.4.0](https://github.com/pksorensen/pks-cli/compare/v6.3.0...v6.4.0) (2026-03-29)


### Features

* enhance Agentics runner commands with new environment variables for server configuration and backward compatibility ([6a09987](https://github.com/pksorensen/pks-cli/commit/6a0998706e1ecdce64491ed6af762f9781b39e21))

## [6.3.0](https://github.com/pksorensen/pks-cli/compare/v6.2.2...v6.3.0) (2026-03-28)


### Features

* add HooksMenuCommand for interactive configuration of hook behavior; implement lint command management in StopCommand ([1da11ea](https://github.com/pksorensen/pks-cli/commit/1da11ea600453aa999570903767a27e3c0c3f08e))
* embed vibecast binary and claude-plugin for local testing; add build-local.sh script ([6a62629](https://github.com/pksorensen/pks-cli/commit/6a62629d13e621e33011e3c05cfad7a659904644))
* enhance devcontainer spawning with real-time output streaming and new ExecInContainerAsync method ([740267d](https://github.com/pksorensen/pks-cli/commit/740267dbba1faac9bca6c61421cc5ba21cdf1e89))
* implement GitHub authentication flow and devcontainer spawning via Docker volumes ([4512d17](https://github.com/pksorensen/pks-cli/commit/4512d178f2e4af068e8e8017c2b278d0aee4e899))
* refactor hook command output handling; update StopCommand to read stdin for stop_hook_active; enhance HookDecision model with Reason property ([6fd4ce2](https://github.com/pksorensen/pks-cli/commit/6fd4ce2ae8901baf090fe3ab1c340aecacd8ddb5))

## [6.2.2](https://github.com/pksorensen/pks-cli/compare/v6.2.1...v6.2.2) (2026-03-27)


### Bug Fixes

* update command option format for project parameter ([2a010b5](https://github.com/pksorensen/pks-cli/commit/2a010b53afe6748e0112dc47175c24385d9079d0))

## [6.2.1](https://github.com/pksorensen/pks-cli/compare/v6.2.0...v6.2.1) (2026-03-27)


### Bug Fixes

* resolve build errors in CI pipeline ([54f5ee9](https://github.com/pksorensen/pks-cli/commit/54f5ee98902a885d50dbcf993f9de006c6d94d57))

## [6.2.0](https://github.com/pksorensen/pks-cli/compare/v6.1.0...v6.2.0) (2026-03-27)


### Features

* add project and server options for auto-registration in Agentics runner ([f6eb40d](https://github.com/pksorensen/pks-cli/commit/f6eb40dcf3e9ee6c567f714bd09f607d30c051cd))
* enhance Agentics runner commands with GitHub integration and project info fetching ([3b94299](https://github.com/pksorensen/pks-cli/commit/3b942997f81b4685bc5cbe4e27fc46a72f0874b1))
* enhance job execution by introducing initial prompt file and staging git credentials ([4276694](https://github.com/pksorensen/pks-cli/commit/4276694378ef6dbbab35062e890acebc4db48d62))
* implement registry management commands and services ([756ce50](https://github.com/pksorensen/pks-cli/commit/756ce506b856e8fc40adaadc4f7b4ae84cb3f231))


### Bug Fixes

* update RegistryRemoveCommand to use RegistrySettings for command execution ([db52fbf](https://github.com/pksorensen/pks-cli/commit/db52fbf04a964c69080dc4f7c94e33bb4ade3efc))

## [6.1.0](https://github.com/pksorensen/pks-cli/compare/v6.0.0...v6.1.0) (2026-03-17)


### Features

* Add acceptance criteria field to Jira issues and update related parsing logic ([a435450](https://github.com/pksorensen/pks-cli/commit/a43545018852a30abd4ca3bc26df9f66209324b3))
* Add Azure AI Foundry authentication and related commands ([b217fc5](https://github.com/pksorensen/pks-cli/commit/b217fc5599745a9822bd672fa5067dbcf607f216))
* Add changelog support to Jira issues with parsing and display functionality ([6970731](https://github.com/pksorensen/pks-cli/commit/69707313ec17f041b35f2f71d1845d0b0ad920af))
* Add Coolify integration for deployment management and instance registration ([d0e455f](https://github.com/pksorensen/pks-cli/commit/d0e455f05c1002a8d220210669e312e2ff72d04e))
* Add debug output option for Jira commands to log HTTP request/response details ([d0e9dfd](https://github.com/pksorensen/pks-cli/commit/d0e9dfd235ffc981705489d701e777aa13c9dd0a))
* add GIT_ASKPASS installation command and update Dockerfiles for tmux support ([be810e4](https://github.com/pksorensen/pks-cli/commit/be810e45370a73c5c199ec48bcfc5aa5595496d1))
* Add issue links support in Jira issue model and browsing command ([edb1f68](https://github.com/pksorensen/pks-cli/commit/edb1f686c08e8642350e55ef7139f4e297e4423a))
* Add support for saving and managing JQL filters in Jira commands ([a48f636](https://github.com/pksorensen/pks-cli/commit/a48f636d09381854de738e782eb39fed1856b825))
* enhance Agentics runner with idle timeout and completion signal checks ([62ccfb0](https://github.com/pksorensen/pks-cli/commit/62ccfb0c850db9a449f32f0c6edf9c19fe098d3d))
* Enhance Coolify integration with environment support and improved app lookup ([8a479f5](https://github.com/pksorensen/pks-cli/commit/8a479f5d6431c082b7a6ade7d0cf29c5b0afab87))
* Enhance Coolify integration with environment support in job processing ([4e0b125](https://github.com/pksorensen/pks-cli/commit/4e0b12580eda2981664269c3e743b28c9e73a544))
* Enhance Coolify integration with environment-aware application lookup ([bf4370c](https://github.com/pksorensen/pks-cli/commit/bf4370cccd2d3641162c607beb3df92df76bb22b))
* Enhance Coolify integration with improved environment handling and strict matching logic ([2f3ad61](https://github.com/pksorensen/pks-cli/commit/2f3ad6147e9f7cb7eaaa7c263275cad7f0f9eadc))
* Enhance Jira authentication and validation with credential normalization and troubleshooting tips for Cloud ([e094eb6](https://github.com/pksorensen/pks-cli/commit/e094eb67d261a77ed13f1c5dfade34c06ff0632e))
* Enhance Jira authentication to support deployment type selection and username/password for Server ([321a7b8](https://github.com/pksorensen/pks-cli/commit/321a7b8363e946db1c5e84297bea737e1d87c8d6))
* Enhance Jira integration by adding support for comments, worklogs, and attachments in issue model and service ([38018c3](https://github.com/pksorensen/pks-cli/commit/38018c3f8a782b478793b336f49517aaa3b9cb97))
* Enhance Jira issue model and service to support additional fields and export functionality ([091c8fd](https://github.com/pksorensen/pks-cli/commit/091c8fd87916314573c09b5f179107f1d6718739))
* Enhance JiraBrowseCommand to load child issues recursively and improve selection interface ([f09d114](https://github.com/pksorensen/pks-cli/commit/f09d114adc232961defc8f83f6a29c3e97424fed))
* Enhance JiraBrowseCommand to load child issues recursively and improve selection interface ([f82135e](https://github.com/pksorensen/pks-cli/commit/f82135e19b84b24ba7e4a355b80d6a293e47cfaa))
* Enhance JiraBrowseCommand with async selection and export functionality for child issues ([ae9f5c8](https://github.com/pksorensen/pks-cli/commit/ae9f5c86231fe40bd16eeb651622e6e675efcaf0))
* Enhance loading indicator in JiraBrowseCommand with improved text formatting ([b86a260](https://github.com/pksorensen/pks-cli/commit/b86a26021bb12231241a01b71d42d3f5a2eb6729))
* Enhance nullability checks and error handling across various services and commands ([9fa310d](https://github.com/pksorensen/pks-cli/commit/9fa310dd54df82952b2a41f42d7c2151d4b54472))
* Implement async loading with spinner for Jira issue tree navigation ([473a625](https://github.com/pksorensen/pks-cli/commit/473a625bae3b547f979e248c2c16571188dbe3d2))
* Implement caching mechanism for stale Jira issues retrieval ([1787d93](https://github.com/pksorensen/pks-cli/commit/1787d93ced9220f6cb390e10c1eb385abdd9945d))
* Implement duplicate registration pruning for GitHub runner ([ea33d60](https://github.com/pksorensen/pks-cli/commit/ea33d60d1ca99c5524ab1484c42a1b37c3df940b))
* Implement interactive tree selection for Jira issues with expand/collapse and multi-select functionality ([f4485d6](https://github.com/pksorensen/pks-cli/commit/f4485d68d9ced511be18d0fce9a40283d9cac4f2))
* Implement Jira authentication command and service ([13b0512](https://github.com/pksorensen/pks-cli/commit/13b0512a7adf913ffe4fd6031971d18df2d0bbb6))
* Implement Jira issue raw fields retrieval and configuration command ([bb52594](https://github.com/pksorensen/pks-cli/commit/bb525943735065044876ebdf0d440eb7d14512fe))
* Implement local cache for previously exported Jira issues and enhance lazy loading of child issues ([04c7282](https://github.com/pksorensen/pks-cli/commit/04c7282ca507b024f58891843334ea617478aa18))
* Implement slugification for issue directory names in JiraBrowseCommand ([b73e857](https://github.com/pksorensen/pks-cli/commit/b73e857f9df1091df129a447fc0ddf0b42cc87dc))
* Improve rendering performance in JiraBrowseCommand with optimized redraw logic ([8ad6c6e](https://github.com/pksorensen/pks-cli/commit/8ad6c6e3a120ed2798a6503f8336fc42b6aae2e9))
* Refactor JiraBrowseCommand to support lazy loading of child issues and improve interactive selection ([ee85514](https://github.com/pksorensen/pks-cli/commit/ee855141190e1cb3aeee306850168c94fdfe83ad))
* Simplify authentication check logic in JiraService by streamlining token and auth method validation ([1f6fcc6](https://github.com/pksorensen/pks-cli/commit/1f6fcc62aa4474b5a5b03c514c7185501e22ffbb))
* Simplify console output in JiraBrowseCommand by replacing markup with plain text ([e282e1a](https://github.com/pksorensen/pks-cli/commit/e282e1a7b905a2b5d8b5662bae6e16127445b4cc))
* Update GitHub runner command options to use positional arguments for repository ([e0db545](https://github.com/pksorensen/pks-cli/commit/e0db545e3b838f3c6dff619cbad97c668344e8dd))
* Update JiraService to persist credentials globally and enhance issue search functionality for Cloud ([1333286](https://github.com/pksorensen/pks-cli/commit/1333286c3c0853622f6cb5be3a6f0a19094fd01d))


### Bug Fixes

* Allow nullable environment parameter in CoolifyLookupService method ([81d16e2](https://github.com/pksorensen/pks-cli/commit/81d16e2c0fd2475e81850f1df81a83b179777b5f))

## [6.0.0](https://github.com/pksorensen/pks-cli/compare/v5.0.0...v6.0.0) (2026-03-04)


### ⚠ BREAKING CHANGES

* Release infrastructure replaced with Release Please
* Release infrastructure replaced with Release Please

### Features

* Add Agentics runner management commands and configuration services ([a4fa663](https://github.com/pksorensen/pks-cli/commit/a4fa6630dff404f690934db9f32b3ee3f527bdf9))
* Add Azure DevOps authentication commands and services ([af70cb0](https://github.com/pksorensen/pks-cli/commit/af70cb0bb50daa9b69384f6c81c1b71275f8ce2f))
* Add comprehensive documentation on VS Code Dev Containers enhancements vs devcontainer CLI ([7c1d65c](https://github.com/pksorensen/pks-cli/commit/7c1d65c765337dc333b29e500997c38f1033f2d9))
* Add devcontainer spawning functionality and related services ([16f9905](https://github.com/pksorensen/pks-cli/commit/16f9905846dc8b095a5e569ca2b65124de450c63))
* Add Git credential server support and proactive token refresh for GitHub authentication ([06692a2](https://github.com/pksorensen/pks-cli/commit/06692a27d1630cd52f50270e03abefc480e74e0f))
* Add NamedContainerPool for managing reusable named containers ([0bd33c5](https://github.com/pksorensen/pks-cli/commit/0bd33c5e22ee756702c06580173b89bb90adae9b))
* Add progress reporting to devcontainer spawning operations ([1137805](https://github.com/pksorensen/pks-cli/commit/11378051ca6871cb2e67a8eec9f51d78b75c363b))
* Add self-contained build and npm version synchronization scripts ([cd6202f](https://github.com/pksorensen/pks-cli/commit/cd6202fcbb6017e6cf0c2a7ce7098d94bcfbf09d))
* add semantic release configuration for multiple templates ([2389ff8](https://github.com/pksorensen/pks-cli/commit/2389ff8d2cf19b4740f8366f407b38fab240ec2e))
* Add unit tests for RunnerConfigurationService, RunnerContainerService, and RunnerDaemonService ([0782bef](https://github.com/pksorensen/pks-cli/commit/0782bef1939ac97e96cf35e86513b89176c96702))
* **cli:** show refresh token status in ado status command ([9d88021](https://github.com/pksorensen/pks-cli/commit/9d88021f8060dd57165de5f28c6ebec7835777a3))
* Enable Docker credential forwarding by default and fix postStartCommand for directory creation ([41f0fd8](https://github.com/pksorensen/pks-cli/commit/41f0fd841be9d786a39c51bafd6eb05403da3bbe))
* enable vnext branch for prerelease versioning ([b0ea3ee](https://github.com/pksorensen/pks-cli/commit/b0ea3ee4d983191ea6d103b22fe8dbe765408583))
* Enhance command execution with working directory support and Windows compatibility ([1634ea8](https://github.com/pksorensen/pks-cli/commit/1634ea896c5b185cba9fa3bf69428e295c3b09d0))
* Enhance CreateOverrideConfigWithJsonElementAsync to include volume name for unique config files ([c614d0a](https://github.com/pksorensen/pks-cli/commit/c614d0a12531acd08bc49379ec001deaf3f6182b))
* Enhance devcontainer CLI detection with multiple approaches ([ae80a9d](https://github.com/pksorensen/pks-cli/commit/ae80a9d11f5f37db7bd10d6abc9a83a248104d42))
* Enhance GitHub authentication and logging, improve devcontainer setup ([8aa606e](https://github.com/pksorensen/pks-cli/commit/8aa606e0774eb13d405745b5f44fd8084dad5ccf))
* Enhance RunDevcontainerUpInBootstrapAsync with Docker config forwarding options ([fd4e827](https://github.com/pksorensen/pks-cli/commit/fd4e82758010770e62922cd7079528b5492eeaed))
* Implement AgenticsRunnerStartCommand to start runner daemon and poll for jobs ([317e02c](https://github.com/pksorensen/pks-cli/commit/317e02ccbf25995d6c33dedc13c526ddd485fbc0))
* Implement bootstrap container strategy for cross-platform devcontainer support ([f072597](https://github.com/pksorensen/pks-cli/commit/f072597f0eeed59cd201b7803a9b401fe656ea89))
* Implement configuration hash detection and synchronization for devcontainers ([e93f0f5](https://github.com/pksorensen/pks-cli/commit/e93f0f56ca68f2a42ec23fd6d9591f9b9964ef01))
* Implement configuration hash service for devcontainer change detection and enhance rebuild options ([43afb65](https://github.com/pksorensen/pks-cli/commit/43afb65efa802467566ca96cebf738bb231371e6))
* Implement token refresh functionality and container discovery in Runner services ([bcc9512](https://github.com/pksorensen/pks-cli/commit/bcc95122932fecd77677d9b1d6ba134cdec42a38))
* Improve Docker socket handling in DevcontainerSpawnerService and add new Dockerfile for VS Code Dev Containers ([6a50c9c](https://github.com/pksorensen/pks-cli/commit/6a50c9cd0fc436ffa8e739c4c51a2cb6507c97be))
* migrate from semantic-release to Release Please ([f364bbb](https://github.com/pksorensen/pks-cli/commit/f364bbb5b3c3dd32043c72c7f47d8d33f5306107))
* migrate from semantic-release to Release Please ([a4d5488](https://github.com/pksorensen/pks-cli/commit/a4d5488775b775948779d2738c572f1086213644))
* refactored things ([a068996](https://github.com/pksorensen/pks-cli/commit/a068996ee53e95eaad61576ecf0d97dc1cd9d050))
* upgrade to .NET 10 and update related configurations ([179435b](https://github.com/pksorensen/pks-cli/commit/179435b888d38cc9aac7a53011503280e8faacf1))


### Bug Fixes

* Add functionality to connect to existing devcontainers and start them if stopped ([8fcdb2b](https://github.com/pksorensen/pks-cli/commit/8fcdb2b32e8803f998db9af57ea94d8fc4c04212))
* add git notes to v1.2.0-rc.10 for semantic-release tracking ([0871b5d](https://github.com/pksorensen/pks-cli/commit/0871b5df26580d33d9978eb2880f59bb257bafbc))
* **cli:** add XML doc comment to AdoSettings class ([d3d514d](https://github.com/pksorensen/pks-cli/commit/d3d514d52cbc9b48ac7b64423ed805269e5b635e))
* **cli:** correct npm publish to use OIDC trusted publishing ([793d141](https://github.com/pksorensen/pks-cli/commit/793d14190974e7808be3dec61598da51bfd49322))
* **cli:** extract token status variable in AdoStatusCommand ([f38ae86](https://github.com/pksorensen/pks-cli/commit/f38ae86e2bc40979f49c9a7c1ba90fb63ad87819))
* **cli:** improve AdoInitCommand documentation ([c864194](https://github.com/pksorensen/pks-cli/commit/c8641948062808ae4a876779528e051a05cf0187))
* **cli:** improve AdoStatusCommand doc comment ([749d698](https://github.com/pksorensen/pks-cli/commit/749d6989df24bd8f3c0f518c5d6c85c9e804379c))
* **cli:** remove duplicate using directive in Program.cs ([363a41f](https://github.com/pksorensen/pks-cli/commit/363a41f3543e107316e160462cb5842b8768f000))
* **cli:** resolve formatting and platform compatibility issues ([6ec9d8e](https://github.com/pksorensen/pks-cli/commit/6ec9d8e13e9277c90614237550256ce1c3f7697d))
* Correct label matching for existing containers and improve logging for project identification ([4ce218f](https://github.com/pksorensen/pks-cli/commit/4ce218f528e5a6ee700bf8dae548cba8a269e5e5))
* Correct resource path for embedded Dockerfile in DevcontainerSpawnerService ([69fac98](https://github.com/pksorensen/pks-cli/commit/69fac987c9eb782c89225fad6a5d97a3fe276ba2))
* DevcontainerSpawnerService to improve override config handling ([3dd4578](https://github.com/pksorensen/pks-cli/commit/3dd45788c228c9056d7c431d7a7a0802e8305915))
* display .NET runtime version in welcome banner ([1a554f6](https://github.com/pksorensen/pks-cli/commit/1a554f6a969ace1b3809617f4b497b3b295b9c2b))
* Enhance Docker credential handling and fix file ownership issues in devcontainer spawning ([0b0ff68](https://github.com/pksorensen/pks-cli/commit/0b0ff68f7c5343086cd3598bb4c44a0a30eb9281))
* Escape markup in error and warning messages for better display ([9e75df1](https://github.com/pksorensen/pks-cli/commit/9e75df1871d2f6427ae45a724f1a9b985e468844))
* Improve JSON normalization by handling direct parsing and comment removal more effectively ([f938279](https://github.com/pksorensen/pks-cli/commit/f938279d2c2d60768b5cac35158a293f9dd419da))
* reset manifest to stable version baselines for main branch ([b49145a](https://github.com/pksorensen/pks-cli/commit/b49145a5d867858bcadd7f20c656a4dd6b508799))
* trigger semantic-release to create v1.2.0-rc.11 ([230763d](https://github.com/pksorensen/pks-cli/commit/230763de7ad31f15e0273ad4d94805c2e90cb136))
* Update Docker credential handling and improve workspace folder resolution in DevcontainerSpawnerService ([688f6d2](https://github.com/pksorensen/pks-cli/commit/688f6d2d1d53cb0ac0cdcf278153cdd7e6b8daaf))
* update NuGet packages to 6.12.4 and remove unnecessary System.IO.Compression ([fcba202](https://github.com/pksorensen/pks-cli/commit/fcba202f8582f40c06f8306043f96442de388c9e))
* Update RunnerDaemonService to utilize NamedContainerPool ([0bd33c5](https://github.com/pksorensen/pks-cli/commit/0bd33c5e22ee756702c06580173b89bb90adae9b))

## [5.1.3-rc.28](https://github.com/pksorensen/pks-cli/compare/v5.1.2-rc.28...v5.1.3-rc.28) (2026-03-04)


### Bug Fixes

* **cli:** extract token status variable in AdoStatusCommand ([f38ae86](https://github.com/pksorensen/pks-cli/commit/f38ae86e2bc40979f49c9a7c1ba90fb63ad87819))

## [5.1.2-rc.28](https://github.com/pksorensen/pks-cli/compare/v5.1.1-rc.28...v5.1.2-rc.28) (2026-03-04)


### Bug Fixes

* **cli:** add XML doc comment to AdoSettings class ([d3d514d](https://github.com/pksorensen/pks-cli/commit/d3d514d52cbc9b48ac7b64423ed805269e5b635e))

## [5.1.1-rc.28](https://github.com/pksorensen/pks-cli/compare/v5.1.0-rc.28...v5.1.1-rc.28) (2026-03-04)


### Bug Fixes

* **cli:** improve AdoInitCommand documentation ([c864194](https://github.com/pksorensen/pks-cli/commit/c8641948062808ae4a876779528e051a05cf0187))

## [5.1.0-rc.28](https://github.com/pksorensen/pks-cli/compare/v5.0.3-rc.28...v5.1.0-rc.28) (2026-03-04)


### Features

* **cli:** show refresh token status in ado status command ([9d88021](https://github.com/pksorensen/pks-cli/commit/9d88021f8060dd57165de5f28c6ebec7835777a3))

## [5.0.3-rc.28](https://github.com/pksorensen/pks-cli/compare/v5.0.2-rc.28...v5.0.3-rc.28) (2026-03-04)


### Bug Fixes

* **cli:** improve AdoStatusCommand doc comment ([749d698](https://github.com/pksorensen/pks-cli/commit/749d6989df24bd8f3c0f518c5d6c85c9e804379c))

## [5.0.2-rc.28](https://github.com/pksorensen/pks-cli/compare/v5.0.1-rc.28...v5.0.2-rc.28) (2026-03-04)


### Bug Fixes

* **cli:** remove duplicate using directive in Program.cs ([363a41f](https://github.com/pksorensen/pks-cli/commit/363a41f3543e107316e160462cb5842b8768f000))

## [5.0.1-rc.28](https://github.com/pksorensen/pks-cli/compare/v5.0.0-rc.28...v5.0.1-rc.28) (2026-03-04)


### Bug Fixes

* **cli:** correct npm publish to use OIDC trusted publishing ([793d141](https://github.com/pksorensen/pks-cli/commit/793d14190974e7808be3dec61598da51bfd49322))

## [5.0.0-rc.28](https://github.com/pksorensen/pks-cli/compare/v4.0.0-rc.28...v5.0.0-rc.28) (2026-03-04)


### ⚠ BREAKING CHANGES

* Release infrastructure replaced with Release Please
* Release infrastructure replaced with Release Please

### Features

* Add Agentics runner management commands and configuration services ([a4fa663](https://github.com/pksorensen/pks-cli/commit/a4fa6630dff404f690934db9f32b3ee3f527bdf9))
* Add Azure DevOps authentication commands and services ([af70cb0](https://github.com/pksorensen/pks-cli/commit/af70cb0bb50daa9b69384f6c81c1b71275f8ce2f))
* Add comprehensive documentation on VS Code Dev Containers enhancements vs devcontainer CLI ([7c1d65c](https://github.com/pksorensen/pks-cli/commit/7c1d65c765337dc333b29e500997c38f1033f2d9))
* Add devcontainer spawning functionality and related services ([16f9905](https://github.com/pksorensen/pks-cli/commit/16f9905846dc8b095a5e569ca2b65124de450c63))
* Add Git credential server support and proactive token refresh for GitHub authentication ([06692a2](https://github.com/pksorensen/pks-cli/commit/06692a27d1630cd52f50270e03abefc480e74e0f))
* Add NamedContainerPool for managing reusable named containers ([0bd33c5](https://github.com/pksorensen/pks-cli/commit/0bd33c5e22ee756702c06580173b89bb90adae9b))
* Add progress reporting to devcontainer spawning operations ([1137805](https://github.com/pksorensen/pks-cli/commit/11378051ca6871cb2e67a8eec9f51d78b75c363b))
* Add self-contained build and npm version synchronization scripts ([cd6202f](https://github.com/pksorensen/pks-cli/commit/cd6202fcbb6017e6cf0c2a7ce7098d94bcfbf09d))
* add semantic release configuration for multiple templates ([2389ff8](https://github.com/pksorensen/pks-cli/commit/2389ff8d2cf19b4740f8366f407b38fab240ec2e))
* Add unit tests for RunnerConfigurationService, RunnerContainerService, and RunnerDaemonService ([0782bef](https://github.com/pksorensen/pks-cli/commit/0782bef1939ac97e96cf35e86513b89176c96702))
* Enable Docker credential forwarding by default and fix postStartCommand for directory creation ([41f0fd8](https://github.com/pksorensen/pks-cli/commit/41f0fd841be9d786a39c51bafd6eb05403da3bbe))
* enable vnext branch for prerelease versioning ([b0ea3ee](https://github.com/pksorensen/pks-cli/commit/b0ea3ee4d983191ea6d103b22fe8dbe765408583))
* Enhance command execution with working directory support and Windows compatibility ([1634ea8](https://github.com/pksorensen/pks-cli/commit/1634ea896c5b185cba9fa3bf69428e295c3b09d0))
* Enhance CreateOverrideConfigWithJsonElementAsync to include volume name for unique config files ([c614d0a](https://github.com/pksorensen/pks-cli/commit/c614d0a12531acd08bc49379ec001deaf3f6182b))
* Enhance devcontainer CLI detection with multiple approaches ([ae80a9d](https://github.com/pksorensen/pks-cli/commit/ae80a9d11f5f37db7bd10d6abc9a83a248104d42))
* Enhance GitHub authentication and logging, improve devcontainer setup ([8aa606e](https://github.com/pksorensen/pks-cli/commit/8aa606e0774eb13d405745b5f44fd8084dad5ccf))
* Enhance RunDevcontainerUpInBootstrapAsync with Docker config forwarding options ([fd4e827](https://github.com/pksorensen/pks-cli/commit/fd4e82758010770e62922cd7079528b5492eeaed))
* Implement AgenticsRunnerStartCommand to start runner daemon and poll for jobs ([317e02c](https://github.com/pksorensen/pks-cli/commit/317e02ccbf25995d6c33dedc13c526ddd485fbc0))
* Implement bootstrap container strategy for cross-platform devcontainer support ([f072597](https://github.com/pksorensen/pks-cli/commit/f072597f0eeed59cd201b7803a9b401fe656ea89))
* Implement configuration hash detection and synchronization for devcontainers ([e93f0f5](https://github.com/pksorensen/pks-cli/commit/e93f0f56ca68f2a42ec23fd6d9591f9b9964ef01))
* Implement configuration hash service for devcontainer change detection and enhance rebuild options ([43afb65](https://github.com/pksorensen/pks-cli/commit/43afb65efa802467566ca96cebf738bb231371e6))
* Implement token refresh functionality and container discovery in Runner services ([bcc9512](https://github.com/pksorensen/pks-cli/commit/bcc95122932fecd77677d9b1d6ba134cdec42a38))
* Improve Docker socket handling in DevcontainerSpawnerService and add new Dockerfile for VS Code Dev Containers ([6a50c9c](https://github.com/pksorensen/pks-cli/commit/6a50c9cd0fc436ffa8e739c4c51a2cb6507c97be))
* migrate from semantic-release to Release Please ([f364bbb](https://github.com/pksorensen/pks-cli/commit/f364bbb5b3c3dd32043c72c7f47d8d33f5306107))
* migrate from semantic-release to Release Please ([a4d5488](https://github.com/pksorensen/pks-cli/commit/a4d5488775b775948779d2738c572f1086213644))
* refactored things ([a068996](https://github.com/pksorensen/pks-cli/commit/a068996ee53e95eaad61576ecf0d97dc1cd9d050))
* upgrade to .NET 10 and update related configurations ([179435b](https://github.com/pksorensen/pks-cli/commit/179435b888d38cc9aac7a53011503280e8faacf1))


### Bug Fixes

* Add functionality to connect to existing devcontainers and start them if stopped ([8fcdb2b](https://github.com/pksorensen/pks-cli/commit/8fcdb2b32e8803f998db9af57ea94d8fc4c04212))
* add git notes to v1.2.0-rc.10 for semantic-release tracking ([0871b5d](https://github.com/pksorensen/pks-cli/commit/0871b5df26580d33d9978eb2880f59bb257bafbc))
* Correct label matching for existing containers and improve logging for project identification ([4ce218f](https://github.com/pksorensen/pks-cli/commit/4ce218f528e5a6ee700bf8dae548cba8a269e5e5))
* Correct resource path for embedded Dockerfile in DevcontainerSpawnerService ([69fac98](https://github.com/pksorensen/pks-cli/commit/69fac987c9eb782c89225fad6a5d97a3fe276ba2))
* DevcontainerSpawnerService to improve override config handling ([3dd4578](https://github.com/pksorensen/pks-cli/commit/3dd45788c228c9056d7c431d7a7a0802e8305915))
* display .NET runtime version in welcome banner ([1a554f6](https://github.com/pksorensen/pks-cli/commit/1a554f6a969ace1b3809617f4b497b3b295b9c2b))
* Enhance Docker credential handling and fix file ownership issues in devcontainer spawning ([0b0ff68](https://github.com/pksorensen/pks-cli/commit/0b0ff68f7c5343086cd3598bb4c44a0a30eb9281))
* Escape markup in error and warning messages for better display ([9e75df1](https://github.com/pksorensen/pks-cli/commit/9e75df1871d2f6427ae45a724f1a9b985e468844))
* Improve JSON normalization by handling direct parsing and comment removal more effectively ([f938279](https://github.com/pksorensen/pks-cli/commit/f938279d2c2d60768b5cac35158a293f9dd419da))
* reset manifest to stable version baselines for main branch ([b49145a](https://github.com/pksorensen/pks-cli/commit/b49145a5d867858bcadd7f20c656a4dd6b508799))
* trigger semantic-release to create v1.2.0-rc.11 ([230763d](https://github.com/pksorensen/pks-cli/commit/230763de7ad31f15e0273ad4d94805c2e90cb136))
* Update Docker credential handling and improve workspace folder resolution in DevcontainerSpawnerService ([688f6d2](https://github.com/pksorensen/pks-cli/commit/688f6d2d1d53cb0ac0cdcf278153cdd7e6b8daaf))
* update NuGet packages to 6.12.4 and remove unnecessary System.IO.Compression ([fcba202](https://github.com/pksorensen/pks-cli/commit/fcba202f8582f40c06f8306043f96442de388c9e))
* Update RunnerDaemonService to utilize NamedContainerPool ([0bd33c5](https://github.com/pksorensen/pks-cli/commit/0bd33c5e22ee756702c06580173b89bb90adae9b))

## [4.0.0-rc.28](https://github.com/pksorensen/pks-cli/compare/v3.1.0-rc.28...v4.0.0-rc.28) (2026-03-03)


### ⚠ BREAKING CHANGES

* Release infrastructure replaced with Release Please
* Release infrastructure replaced with Release Please

### Features

* Add Agentics runner management commands and configuration services ([a4fa663](https://github.com/pksorensen/pks-cli/commit/a4fa6630dff404f690934db9f32b3ee3f527bdf9))
* Add Azure DevOps authentication commands and services ([af70cb0](https://github.com/pksorensen/pks-cli/commit/af70cb0bb50daa9b69384f6c81c1b71275f8ce2f))
* Add comprehensive documentation on VS Code Dev Containers enhancements vs devcontainer CLI ([7c1d65c](https://github.com/pksorensen/pks-cli/commit/7c1d65c765337dc333b29e500997c38f1033f2d9))
* Add devcontainer spawning functionality and related services ([16f9905](https://github.com/pksorensen/pks-cli/commit/16f9905846dc8b095a5e569ca2b65124de450c63))
* Add Git credential server support and proactive token refresh for GitHub authentication ([06692a2](https://github.com/pksorensen/pks-cli/commit/06692a27d1630cd52f50270e03abefc480e74e0f))
* Add NamedContainerPool for managing reusable named containers ([0bd33c5](https://github.com/pksorensen/pks-cli/commit/0bd33c5e22ee756702c06580173b89bb90adae9b))
* Add progress reporting to devcontainer spawning operations ([1137805](https://github.com/pksorensen/pks-cli/commit/11378051ca6871cb2e67a8eec9f51d78b75c363b))
* Add self-contained build and npm version synchronization scripts ([cd6202f](https://github.com/pksorensen/pks-cli/commit/cd6202fcbb6017e6cf0c2a7ce7098d94bcfbf09d))
* add semantic release configuration for multiple templates ([2389ff8](https://github.com/pksorensen/pks-cli/commit/2389ff8d2cf19b4740f8366f407b38fab240ec2e))
* Add unit tests for RunnerConfigurationService, RunnerContainerService, and RunnerDaemonService ([0782bef](https://github.com/pksorensen/pks-cli/commit/0782bef1939ac97e96cf35e86513b89176c96702))
* Enable Docker credential forwarding by default and fix postStartCommand for directory creation ([41f0fd8](https://github.com/pksorensen/pks-cli/commit/41f0fd841be9d786a39c51bafd6eb05403da3bbe))
* enable vnext branch for prerelease versioning ([b0ea3ee](https://github.com/pksorensen/pks-cli/commit/b0ea3ee4d983191ea6d103b22fe8dbe765408583))
* Enhance command execution with working directory support and Windows compatibility ([1634ea8](https://github.com/pksorensen/pks-cli/commit/1634ea896c5b185cba9fa3bf69428e295c3b09d0))
* Enhance CreateOverrideConfigWithJsonElementAsync to include volume name for unique config files ([c614d0a](https://github.com/pksorensen/pks-cli/commit/c614d0a12531acd08bc49379ec001deaf3f6182b))
* Enhance devcontainer CLI detection with multiple approaches ([ae80a9d](https://github.com/pksorensen/pks-cli/commit/ae80a9d11f5f37db7bd10d6abc9a83a248104d42))
* Enhance GitHub authentication and logging, improve devcontainer setup ([8aa606e](https://github.com/pksorensen/pks-cli/commit/8aa606e0774eb13d405745b5f44fd8084dad5ccf))
* Enhance RunDevcontainerUpInBootstrapAsync with Docker config forwarding options ([fd4e827](https://github.com/pksorensen/pks-cli/commit/fd4e82758010770e62922cd7079528b5492eeaed))
* Implement AgenticsRunnerStartCommand to start runner daemon and poll for jobs ([317e02c](https://github.com/pksorensen/pks-cli/commit/317e02ccbf25995d6c33dedc13c526ddd485fbc0))
* Implement bootstrap container strategy for cross-platform devcontainer support ([f072597](https://github.com/pksorensen/pks-cli/commit/f072597f0eeed59cd201b7803a9b401fe656ea89))
* Implement configuration hash detection and synchronization for devcontainers ([e93f0f5](https://github.com/pksorensen/pks-cli/commit/e93f0f56ca68f2a42ec23fd6d9591f9b9964ef01))
* Implement configuration hash service for devcontainer change detection and enhance rebuild options ([43afb65](https://github.com/pksorensen/pks-cli/commit/43afb65efa802467566ca96cebf738bb231371e6))
* Implement token refresh functionality and container discovery in Runner services ([bcc9512](https://github.com/pksorensen/pks-cli/commit/bcc95122932fecd77677d9b1d6ba134cdec42a38))
* Improve Docker socket handling in DevcontainerSpawnerService and add new Dockerfile for VS Code Dev Containers ([6a50c9c](https://github.com/pksorensen/pks-cli/commit/6a50c9cd0fc436ffa8e739c4c51a2cb6507c97be))
* migrate from semantic-release to Release Please ([f364bbb](https://github.com/pksorensen/pks-cli/commit/f364bbb5b3c3dd32043c72c7f47d8d33f5306107))
* migrate from semantic-release to Release Please ([a4d5488](https://github.com/pksorensen/pks-cli/commit/a4d5488775b775948779d2738c572f1086213644))
* refactored things ([a068996](https://github.com/pksorensen/pks-cli/commit/a068996ee53e95eaad61576ecf0d97dc1cd9d050))
* upgrade to .NET 10 and update related configurations ([179435b](https://github.com/pksorensen/pks-cli/commit/179435b888d38cc9aac7a53011503280e8faacf1))


### Bug Fixes

* Add functionality to connect to existing devcontainers and start them if stopped ([8fcdb2b](https://github.com/pksorensen/pks-cli/commit/8fcdb2b32e8803f998db9af57ea94d8fc4c04212))
* add git notes to v1.2.0-rc.10 for semantic-release tracking ([0871b5d](https://github.com/pksorensen/pks-cli/commit/0871b5df26580d33d9978eb2880f59bb257bafbc))
* Correct label matching for existing containers and improve logging for project identification ([4ce218f](https://github.com/pksorensen/pks-cli/commit/4ce218f528e5a6ee700bf8dae548cba8a269e5e5))
* Correct resource path for embedded Dockerfile in DevcontainerSpawnerService ([69fac98](https://github.com/pksorensen/pks-cli/commit/69fac987c9eb782c89225fad6a5d97a3fe276ba2))
* DevcontainerSpawnerService to improve override config handling ([3dd4578](https://github.com/pksorensen/pks-cli/commit/3dd45788c228c9056d7c431d7a7a0802e8305915))
* display .NET runtime version in welcome banner ([1a554f6](https://github.com/pksorensen/pks-cli/commit/1a554f6a969ace1b3809617f4b497b3b295b9c2b))
* Enhance Docker credential handling and fix file ownership issues in devcontainer spawning ([0b0ff68](https://github.com/pksorensen/pks-cli/commit/0b0ff68f7c5343086cd3598bb4c44a0a30eb9281))
* Escape markup in error and warning messages for better display ([9e75df1](https://github.com/pksorensen/pks-cli/commit/9e75df1871d2f6427ae45a724f1a9b985e468844))
* Improve JSON normalization by handling direct parsing and comment removal more effectively ([f938279](https://github.com/pksorensen/pks-cli/commit/f938279d2c2d60768b5cac35158a293f9dd419da))
* reset manifest to stable version baselines for main branch ([b49145a](https://github.com/pksorensen/pks-cli/commit/b49145a5d867858bcadd7f20c656a4dd6b508799))
* trigger semantic-release to create v1.2.0-rc.11 ([230763d](https://github.com/pksorensen/pks-cli/commit/230763de7ad31f15e0273ad4d94805c2e90cb136))
* Update Docker credential handling and improve workspace folder resolution in DevcontainerSpawnerService ([688f6d2](https://github.com/pksorensen/pks-cli/commit/688f6d2d1d53cb0ac0cdcf278153cdd7e6b8daaf))
* update NuGet packages to 6.12.4 and remove unnecessary System.IO.Compression ([fcba202](https://github.com/pksorensen/pks-cli/commit/fcba202f8582f40c06f8306043f96442de388c9e))
* Update RunnerDaemonService to utilize NamedContainerPool ([0bd33c5](https://github.com/pksorensen/pks-cli/commit/0bd33c5e22ee756702c06580173b89bb90adae9b))

## [3.1.0-rc.28](https://github.com/pksorensen/pks-cli/compare/v3.0.0-rc.28...v3.1.0-rc.28) (2026-02-26)


### Features

* Add NamedContainerPool for managing reusable named containers ([0bd33c5](https://github.com/pksorensen/pks-cli/commit/0bd33c5e22ee756702c06580173b89bb90adae9b))
* Add unit tests for RunnerConfigurationService, RunnerContainerService, and RunnerDaemonService ([0782bef](https://github.com/pksorensen/pks-cli/commit/0782bef1939ac97e96cf35e86513b89176c96702))


### Bug Fixes

* update NuGet packages to 6.12.4 and remove unnecessary System.IO.Compression ([fcba202](https://github.com/pksorensen/pks-cli/commit/fcba202f8582f40c06f8306043f96442de388c9e))
* Update RunnerDaemonService to utilize NamedContainerPool ([0bd33c5](https://github.com/pksorensen/pks-cli/commit/0bd33c5e22ee756702c06580173b89bb90adae9b))

## [3.0.0-rc.28](https://github.com/pksorensen/pks-cli/compare/v2.0.0-rc.28...v3.0.0-rc.28) (2026-02-22)


### ⚠ BREAKING CHANGES

* Release infrastructure replaced with Release Please

### Features

* migrate from semantic-release to Release Please ([f364bbb](https://github.com/pksorensen/pks-cli/commit/f364bbb5b3c3dd32043c72c7f47d8d33f5306107))

## [3.0.0-rc.28](https://github.com/pksorensen/pks-cli/compare/v2.0.0-rc.28...v3.0.0-rc.28) (2026-02-21)


### ⚠ BREAKING CHANGES

* Release infrastructure replaced with Release Please

### Features

* migrate from semantic-release to Release Please ([f364bbb](https://github.com/pksorensen/pks-cli/commit/f364bbb5b3c3dd32043c72c7f47d8d33f5306107))

## [2.0.0-rc.28](https://github.com/pksorensen/pks-cli/compare/v1.2.0-rc.28...v2.0.0-rc.28) (2026-02-21)


### ⚠ BREAKING CHANGES

* Release infrastructure replaced with Release Please

### Features

* Add comprehensive documentation on VS Code Dev Containers enhancements vs devcontainer CLI ([7c1d65c](https://github.com/pksorensen/pks-cli/commit/7c1d65c765337dc333b29e500997c38f1033f2d9))
* Add devcontainer spawning functionality and related services ([16f9905](https://github.com/pksorensen/pks-cli/commit/16f9905846dc8b095a5e569ca2b65124de450c63))
* Add progress reporting to devcontainer spawning operations ([1137805](https://github.com/pksorensen/pks-cli/commit/11378051ca6871cb2e67a8eec9f51d78b75c363b))
* Add self-contained build and npm version synchronization scripts ([cd6202f](https://github.com/pksorensen/pks-cli/commit/cd6202fcbb6017e6cf0c2a7ce7098d94bcfbf09d))
* add semantic release configuration for multiple templates ([2389ff8](https://github.com/pksorensen/pks-cli/commit/2389ff8d2cf19b4740f8366f407b38fab240ec2e))
* Enable Docker credential forwarding by default and fix postStartCommand for directory creation ([41f0fd8](https://github.com/pksorensen/pks-cli/commit/41f0fd841be9d786a39c51bafd6eb05403da3bbe))
* enable vnext branch for prerelease versioning ([b0ea3ee](https://github.com/pksorensen/pks-cli/commit/b0ea3ee4d983191ea6d103b22fe8dbe765408583))
* Enhance command execution with working directory support and Windows compatibility ([1634ea8](https://github.com/pksorensen/pks-cli/commit/1634ea896c5b185cba9fa3bf69428e295c3b09d0))
* Enhance CreateOverrideConfigWithJsonElementAsync to include volume name for unique config files ([c614d0a](https://github.com/pksorensen/pks-cli/commit/c614d0a12531acd08bc49379ec001deaf3f6182b))
* Enhance devcontainer CLI detection with multiple approaches ([ae80a9d](https://github.com/pksorensen/pks-cli/commit/ae80a9d11f5f37db7bd10d6abc9a83a248104d42))
* Enhance RunDevcontainerUpInBootstrapAsync with Docker config forwarding options ([fd4e827](https://github.com/pksorensen/pks-cli/commit/fd4e82758010770e62922cd7079528b5492eeaed))
* Implement bootstrap container strategy for cross-platform devcontainer support ([f072597](https://github.com/pksorensen/pks-cli/commit/f072597f0eeed59cd201b7803a9b401fe656ea89))
* Implement configuration hash detection and synchronization for devcontainers ([e93f0f5](https://github.com/pksorensen/pks-cli/commit/e93f0f56ca68f2a42ec23fd6d9591f9b9964ef01))
* Implement configuration hash service for devcontainer change detection and enhance rebuild options ([43afb65](https://github.com/pksorensen/pks-cli/commit/43afb65efa802467566ca96cebf738bb231371e6))
* Improve Docker socket handling in DevcontainerSpawnerService and add new Dockerfile for VS Code Dev Containers ([6a50c9c](https://github.com/pksorensen/pks-cli/commit/6a50c9cd0fc436ffa8e739c4c51a2cb6507c97be))
* migrate from semantic-release to Release Please ([a4d5488](https://github.com/pksorensen/pks-cli/commit/a4d5488775b775948779d2738c572f1086213644))
* refactored things ([a068996](https://github.com/pksorensen/pks-cli/commit/a068996ee53e95eaad61576ecf0d97dc1cd9d050))
* upgrade to .NET 10 and update related configurations ([179435b](https://github.com/pksorensen/pks-cli/commit/179435b888d38cc9aac7a53011503280e8faacf1))


### Bug Fixes

* Add functionality to connect to existing devcontainers and start them if stopped ([8fcdb2b](https://github.com/pksorensen/pks-cli/commit/8fcdb2b32e8803f998db9af57ea94d8fc4c04212))
* add git notes to v1.2.0-rc.10 for semantic-release tracking ([0871b5d](https://github.com/pksorensen/pks-cli/commit/0871b5df26580d33d9978eb2880f59bb257bafbc))
* Correct label matching for existing containers and improve logging for project identification ([4ce218f](https://github.com/pksorensen/pks-cli/commit/4ce218f528e5a6ee700bf8dae548cba8a269e5e5))
* Correct resource path for embedded Dockerfile in DevcontainerSpawnerService ([69fac98](https://github.com/pksorensen/pks-cli/commit/69fac987c9eb782c89225fad6a5d97a3fe276ba2))
* DevcontainerSpawnerService to improve override config handling ([3dd4578](https://github.com/pksorensen/pks-cli/commit/3dd45788c228c9056d7c431d7a7a0802e8305915))
* display .NET runtime version in welcome banner ([1a554f6](https://github.com/pksorensen/pks-cli/commit/1a554f6a969ace1b3809617f4b497b3b295b9c2b))
* Enhance Docker credential handling and fix file ownership issues in devcontainer spawning ([0b0ff68](https://github.com/pksorensen/pks-cli/commit/0b0ff68f7c5343086cd3598bb4c44a0a30eb9281))
* Escape markup in error and warning messages for better display ([9e75df1](https://github.com/pksorensen/pks-cli/commit/9e75df1871d2f6427ae45a724f1a9b985e468844))
* Improve JSON normalization by handling direct parsing and comment removal more effectively ([f938279](https://github.com/pksorensen/pks-cli/commit/f938279d2c2d60768b5cac35158a293f9dd419da))
* trigger semantic-release to create v1.2.0-rc.11 ([230763d](https://github.com/pksorensen/pks-cli/commit/230763de7ad31f15e0273ad4d94805c2e90cb136))
* Update Docker credential handling and improve workspace folder resolution in DevcontainerSpawnerService ([688f6d2](https://github.com/pksorensen/pks-cli/commit/688f6d2d1d53cb0ac0cdcf278153cdd7e6b8daaf))

## [1.2.0-rc.9] - Latest

See releases for detailed changelog.
