# Changelog

## [0.19.4](https://github.com/rudderlabs/ai-sdk-dotnet/compare/v0.19.3...v0.19.4) (2026-12-14)


### Bug Fixes

* **core:** mask bare Groq, xAI and Hugging Face API keys [SDK-7658] ([#35](https://github.com/rudderlabs/ai-sdk-dotnet/issues/35)) ([b576643](https://github.com/rudderlabs/ai-sdk-dotnet/commit/b576643d810f6dbf14a91b79af93481013113054))

## [0.19.3](https://github.com/rudderlabs/ai-sdk-dotnet/compare/v0.19.2...v0.19.3) (2026-12-11)


### Miscellaneous

* add a CI passed summary job [SDK-7587] ([#31](https://github.com/rudderlabs/ai-sdk-dotnet/issues/31)) ([f60e450](https://github.com/rudderlabs/ai-sdk-dotnet/commit/f60e450e2829de2a56fedd33c48a711a5ae5a024))
* post release results to Slack [SDK-7644] ([#33](https://github.com/rudderlabs/ai-sdk-dotnet/issues/33)) ([9165689](https://github.com/rudderlabs/ai-sdk-dotnet/commit/9165689f590c4b5413320a5b8f2af8294fa73124))
* scope CODEOWNERS to .github [SDK-7587] ([#30](https://github.com/rudderlabs/ai-sdk-dotnet/issues/30)) ([226c89a](https://github.com/rudderlabs/ai-sdk-dotnet/commit/226c89a135c3dcf73c318e6d912696ebf7560f7d))

## [0.19.2](https://github.com/rudderlabs/ai-sdk-dotnet/compare/v0.19.1...v0.19.2) (2026-12-10)


### Bug Fixes

* **capture:** trim input messages to the event size in linear time [SDK-7300] ([#19](https://github.com/rudderlabs/ai-sdk-dotnet/issues/19)) ([024e09a](https://github.com/rudderlabs/ai-sdk-dotnet/commit/024e09a2baae58857a2ee3af8303f4f65b97f678))
* **core:** bound the app-map walk at 100,000 values [SDK-7326] ([#20](https://github.com/rudderlabs/ai-sdk-dotnet/issues/20)) ([3d57494](https://github.com/rudderlabs/ai-sdk-dotnet/commit/3d57494331e70a6b7c2c010e73128e1f75fce92b))
* **core:** cut query strings from captured media URIs [SDK-7591] ([#27](https://github.com/rudderlabs/ai-sdk-dotnet/issues/27)) ([509d108](https://github.com/rudderlabs/ai-sdk-dotnet/commit/509d10815c703924cdb4524095c873cd918b5a54))
* **core:** read the app's context only in the bounded walk [SDK-7326] ([#26](https://github.com/rudderlabs/ai-sdk-dotnet/issues/26)) ([de47809](https://github.com/rudderlabs/ai-sdk-dotnet/commit/de47809d5b9032a687666a8d33f6ed846bbddf77))
* **deps:** raise System.Text.Json to 10.0.16 [SDK-7587] ([#24](https://github.com/rudderlabs/ai-sdk-dotnet/issues/24)) ([c2fa979](https://github.com/rudderlabs/ai-sdk-dotnet/commit/c2fa9799b30370883d7dfb882f4fbb1b979d8d4c))
* keep reasoning tokens when the output total is unknown [SDK-7572] ([#28](https://github.com/rudderlabs/ai-sdk-dotnet/issues/28)) ([8ca22b2](https://github.com/rudderlabs/ai-sdk-dotnet/commit/8ca22b2e83741f87b9a2b01ee90957bb32cdbad9))
* keep tool-call IDs and set answer TTFT from RecordCall [SDK-7547] ([#18](https://github.com/rudderlabs/ai-sdk-dotnet/issues/18)) ([5e2a045](https://github.com/rudderlabs/ai-sdk-dotnet/commit/5e2a045694714eb470f0fe187fe94faf03b58bff))
* support OpenAI 2.1.0 and the latest provider releases [SDK-7548] ([#21](https://github.com/rudderlabs/ai-sdk-dotnet/issues/21)) ([6c334be](https://github.com/rudderlabs/ai-sdk-dotnet/commit/6c334bed3b78f6ef87390480b9ea703db8654c10))


### Miscellaneous

* run every job on GitHub-hosted runners [SDK-7587] ([#23](https://github.com/rudderlabs/ai-sdk-dotnet/issues/23)) ([3c29679](https://github.com/rudderlabs/ai-sdk-dotnet/commit/3c296796760859d3d06360547042bc859727a7d5))
* **spec:** mirror the Claude reasoning fixture [SDK-7572] ([#29](https://github.com/rudderlabs/ai-sdk-dotnet/issues/29)) ([3503954](https://github.com/rudderlabs/ai-sdk-dotnet/commit/3503954018b29fdb9a839f2a3b7bebee407b6e97))


### Documentation

* add auth notes; MCP example ignores X-User-Id in --live [SDK-7587] ([#25](https://github.com/rudderlabs/ai-sdk-dotnet/issues/25)) ([b09473f](https://github.com/rudderlabs/ai-sdk-dotnet/commit/b09473fc1da4ac0fd0529274780efedee093cf29))

## [0.19.1](https://github.com/rudderlabs/ai-sdk-dotnet/compare/v0.19.0...v0.19.1) (2026-12-07)


### Bug Fixes

* **check:** accept deep captures, anchor what-changes keys [SDK-7490] ([#16](https://github.com/rudderlabs/ai-sdk-dotnet/issues/16)) ([ae7d6ed](https://github.com/rudderlabs/ai-sdk-dotnet/commit/ae7d6ed89efec5b84da7a6643f2dddde46a317b6))

## [0.19.0](https://github.com/rudderlabs/ai-sdk-dotnet/compare/v0.18.0...v0.19.0) (2026-12-07)


### Features

* **check:** add the event checker as a .NET tool [SDK-7490] ([#15](https://github.com/rudderlabs/ai-sdk-dotnet/issues/15)) ([70ea0fe](https://github.com/rudderlabs/ai-sdk-dotnet/commit/70ea0fe53d1da2606220823fe6c0522e81b31394))


### Miscellaneous

* **mcp:** widen handler duration bounds for slow CI runners [SDK-7440] ([#13](https://github.com/rudderlabs/ai-sdk-dotnet/issues/13)) ([f1c7342](https://github.com/rudderlabs/ai-sdk-dotnet/commit/f1c734228e5304cea14cad15611ba626aba457b6))

## [0.18.0](https://github.com/rudderlabs/ai-sdk-dotnet/compare/v0.17.0...v0.18.0) (2026-12-07)


### Features

* **mcp:** track servers built on the official MCP C# SDK [SDK-7440] ([#10](https://github.com/rudderlabs/ai-sdk-dotnet/issues/10)) ([885012d](https://github.com/rudderlabs/ai-sdk-dotnet/commit/885012d3a2bac7201167aee4e10342b9f269608d))


### Miscellaneous

* **mcp:** stabilize timing and write expiry tests [SDK-7440] ([#12](https://github.com/rudderlabs/ai-sdk-dotnet/issues/12)) ([ca63555](https://github.com/rudderlabs/ai-sdk-dotnet/commit/ca63555df76e31436a3818bf3f1db971e341d2d9))

## 0.17.0 (2026-12-04)


### Features

* add the RudderStack.AI core with Node parity [SDK-7403] ([#2](https://github.com/rudderlabs/ai-sdk-dotnet/issues/2)) ([90f1efb](https://github.com/rudderlabs/ai-sdk-dotnet/commit/90f1efb15d4c1b1a67a5aaae3ababa6d8510fc8c))
* **extensions-ai:** add the IChatClient middleware [SDK-7403] ([#7](https://github.com/rudderlabs/ai-sdk-dotnet/issues/7)) ([0c6cd65](https://github.com/rudderlabs/ai-sdk-dotnet/commit/0c6cd65aac23df6345f333609109e02a51725497))
* **openai:** add the OpenAI pipeline policy integration [SDK-7403] ([#6](https://github.com/rudderlabs/ai-sdk-dotnet/issues/6)) ([925dc02](https://github.com/rudderlabs/ai-sdk-dotnet/commit/925dc028e4596f1167f933f1510c31c72e816ce0))


### Miscellaneous

* initial commit ([bc6372f](https://github.com/rudderlabs/ai-sdk-dotnet/commit/bc6372fb9529caae1d0017446b7e5fbf36d59096))
* scaffold solution, test kit, CI and release workflows [SDK-7403] ([#1](https://github.com/rudderlabs/ai-sdk-dotnet/issues/1)) ([776ce1d](https://github.com/rudderlabs/ai-sdk-dotnet/commit/776ce1dd0bcea0992e2e64846b00b927385f46d2))


### Documentation

* add the README and guides [SDK-7403] ([#9](https://github.com/rudderlabs/ai-sdk-dotnet/issues/9)) ([aa1a271](https://github.com/rudderlabs/ai-sdk-dotnet/commit/aa1a271c26b1c66c3116029002eab2b934cafcd2))
* **examples:** add provider sample apps [SDK-7403] ([#8](https://github.com/rudderlabs/ai-sdk-dotnet/issues/8)) ([a0f23a5](https://github.com/rudderlabs/ai-sdk-dotnet/commit/a0f23a54eab5cb17fa0de16febfdd3f7f92104fb))
* **examples:** add scenario sample apps [SDK-7403] ([#5](https://github.com/rudderlabs/ai-sdk-dotnet/issues/5)) ([0ffb570](https://github.com/rudderlabs/ai-sdk-dotnet/commit/0ffb5702ec99a0015bb0cf0c0a2661d2493bf8fb))

## Changelog
