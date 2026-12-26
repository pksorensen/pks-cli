# Changelog - PKS.Templates.PksFullstack

All notable changes to the PKS Fullstack template will be documented in this file.

This template follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html) and uses [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/).

## [4.1.1](https://github.com/pksorensen/pks-cli/compare/pks-fullstack-v4.1.0...pks-fullstack-v4.1.1) (2026-12-26)


### Bug Fixes

* **codex:** a sign-in is used only at the platform it was made for ([4ed8ce4](https://github.com/pksorensen/pks-cli/commit/4ed8ce457720fd96a4d2177fc6a1707d0c20fccd))

## [4.1.0](https://github.com/pksorensen/pks-cli/compare/pks-fullstack-v4.0.0...pks-fullstack-v4.1.0) (2026-03-17)


### Features

* add GIT_ASKPASS installation command and update Dockerfiles for tmux support ([be810e4](https://github.com/pksorensen/pks-cli/commit/be810e45370a73c5c199ec48bcfc5aa5595496d1))

## [4.0.0](https://github.com/pksorensen/pks-cli/compare/pks-fullstack-v3.0.0...pks-fullstack-v4.0.0) (2026-03-04)


### ⚠ BREAKING CHANGES

* Release infrastructure replaced with Release Please
* Release infrastructure replaced with Release Please

### Features

* Add devcontainer spawning functionality and related services ([16f9905](https://github.com/pksorensen/pks-cli/commit/16f9905846dc8b095a5e569ca2b65124de450c63))
* Add PKS Fullstack DevContainer template with comprehensive setup ([5c4bf23](https://github.com/pksorensen/pks-cli/commit/5c4bf23abd95aa83f35c797192ecc7f3dc43bb0f))
* add semantic release configuration for multiple templates ([2389ff8](https://github.com/pksorensen/pks-cli/commit/2389ff8d2cf19b4740f8366f407b38fab240ec2e))
* add semantic-release configurations for new templates and update paths ([6ce5889](https://github.com/pksorensen/pks-cli/commit/6ce588946eac4811858a92c81738fcb4d388536b))
* enable vnext branch for prerelease versioning ([b0ea3ee](https://github.com/pksorensen/pks-cli/commit/b0ea3ee4d983191ea6d103b22fe8dbe765408583))
* Implement configuration hash service for devcontainer change detection and enhance rebuild options ([43afb65](https://github.com/pksorensen/pks-cli/commit/43afb65efa802467566ca96cebf738bb231371e6))
* migrate from semantic-release to Release Please ([f364bbb](https://github.com/pksorensen/pks-cli/commit/f364bbb5b3c3dd32043c72c7f47d8d33f5306107))
* migrate from semantic-release to Release Please ([a4d5488](https://github.com/pksorensen/pks-cli/commit/a4d5488775b775948779d2738c572f1086213644))


### Bug Fixes

* add git notes to v1.2.0-rc.10 for semantic-release tracking ([0871b5d](https://github.com/pksorensen/pks-cli/commit/0871b5df26580d33d9978eb2880f59bb257bafbc))
* **cli:** correct npm publish to use OIDC trusted publishing ([793d141](https://github.com/pksorensen/pks-cli/commit/793d14190974e7808be3dec61598da51bfd49322))
* Enhance Docker credential handling and fix file ownership issues in devcontainer spawning ([0b0ff68](https://github.com/pksorensen/pks-cli/commit/0b0ff68f7c5343086cd3598bb4c44a0a30eb9281))
* Include .env template files in all template packages ([d793177](https://github.com/pksorensen/pks-cli/commit/d793177003cee03ad4d79dd38e9c134069647b21))
* reset manifest to stable version baselines for main branch ([b49145a](https://github.com/pksorensen/pks-cli/commit/b49145a5d867858bcadd7f20c656a4dd6b508799))
* trigger semantic-release to create v1.2.0-rc.11 ([230763d](https://github.com/pksorensen/pks-cli/commit/230763de7ad31f15e0273ad4d94805c2e90cb136))
* update Dockerfile and devcontainer.json to use latest base image tag ([64bdd86](https://github.com/pksorensen/pks-cli/commit/64bdd8612709f5d76f96b6b504a323b83adfbe2f))

## [3.0.0-rc.13](https://github.com/pksorensen/pks-cli/compare/pks-fullstack-v2.0.0-rc.13...pks-fullstack-v3.0.0-rc.13) (2026-02-21)


### ⚠ BREAKING CHANGES

* Release infrastructure replaced with Release Please

### Features

* migrate from semantic-release to Release Please ([f364bbb](https://github.com/pksorensen/pks-cli/commit/f364bbb5b3c3dd32043c72c7f47d8d33f5306107))

## [2.0.0-rc.13](https://github.com/pksorensen/pks-cli/compare/pks-fullstack-v1.2.0-rc.13...pks-fullstack-v2.0.0-rc.13) (2026-02-21)


### ⚠ BREAKING CHANGES

* Release infrastructure replaced with Release Please

### Features

* migrate from semantic-release to Release Please ([a4d5488](https://github.com/pksorensen/pks-cli/commit/a4d5488775b775948779d2738c572f1086213644))

## [1.0.0] - Initial Release

Initial release of the fullstack template with Node.js 20, .NET 8+10.
