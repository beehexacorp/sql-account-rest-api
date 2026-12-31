# Execution ledger: API self-recovery

- Plan: `spec-and-plan.md`, approved 2026-12-31 (Q1-Q4 as recommended, Q5: current Windows machine plus a Firebird server). Repo: beehexacorp/sql-account-rest-api. Branch `feature/api-self-recovery`, base `dev` @ 85991b3. Story 3.1 is a separate PR in beehexacorp/sql-account-cli.
- Never commit to `dev` or `main`; no merge, no release. Epic 2 is not released before story 1.1 confirms H1.
- Order: 1.1, 2.1, 2.2, 2.5, 2.3, 2.4, 3.1, 3.2, 3.3. While 1.1 waits for Windows, the plan allows 2.2, 2.3, 2.4 with fakes.
- Model rule: code by claude-opus-5-5 Low, review by claude-opus-5-5 High; the coordinator plans, verifies and does git.
- Code review rounds used: 2 of 3.

| Story | State |
|---|---|
| 1.1 | instructions sent to Windows (message 005 on feature/api-troubleshooter) |
| 2.2, 2.3, 2.4 | implemented and reviewed with fakes; not tested on Windows |
| 2.1, 2.5 | wait for 1.1 (final error list, process ownership) |
| 3.1, 3.2, 3.3 | not started |
- Story 3.1 delivery: this GitHub account has only READ on beehexacorp/sql-account-cli; the user must grant write access or approve a fork.
- Safety addition (from Windows reply 005): Login(user, password) names no company, so a reset must confirm it is in the same database before serving anything; otherwise COMPANY_CHANGED. Part of the verification step in 4.2. Windows questions U5 (is MON$DATABASE_NAME readable) and U6 (does the API-style login return to the same company) added to story 1.1.
- 2.2, 2.3, 2.4 built with fakes (agent a872bcfd, claude-opus-5-5 Low). Coordinator rerun on a copy: 62 pass; win-x64 publish OK, no test files in it. Recovery:Enabled=false. Review round 1 started (agent 649dde4d, claude-opus-5-5 High), uncommitted diff over c40435a.
- Coordinator findings, kept for the merge with round 1: (C1) explicit login reuses the dead COM object when the session is lost, so LOGIN_REQUIRED may have no way out; (C2) waits on a running reset or login have no limit, so one hung COM call blocks every request, the explicit login included.
- Review round 1 of 3 done (snapshot review-r1): 9 findings (4 high, 2 medium, 3 low), all accepted; they include C1 and C2, which the user also asked to fix. Confirmed clean: Save() at most once, no change when Enabled=false, no path or SQL in logs. All patches must be applied and verified before round 2.
- Round 1 patches (C1, C2, R1-R9) applied; coordinator read the new session manager and reran on a copy: 84 pass, publish OK. Two leftovers of C2 found by that reading (unbounded Release in Reset, unbounded CaptureIdentityOnce) sent back; round 2 starts after them.
- C2 leftovers fixed (bounded Release in Reset, bounded identity capture), plus one bug from the C1 rewrite that the implementer found (identity marked as tried although unread). Coordinator rerun on a copy: 86 pass, publish OK. Review round 2 of 3 started on snapshot review-r2.
- Review round 2 of 3 (649dde4d, claude-opus-5-5 High, snapshot review-r2): all 9 round 1 fixes hold, no blocker for a push with the switch off. New: (medium) API restart lifts COMPANY_CHANGED; (low) a hanging identity read refuses the explicit login. Both accepted. Patch by a872bcfd: baseline kept as a SHA-256 hash in memory and in a file next to credentials.enc; explicit login may drop an app whose pending call is an identity read.
- Round 2 patches applied by a872bcfd, read line by line and accepted by the coordinator (direct verification, not a new review round). Coordinator rerun on a copy: 100 pass, 0 fail; win-x64 publish OK, no test files in it. Not checked: file rights of the service account on Windows, real SQL Account, COM and Firebird. Rounds used: 2 of 3; round 3 is kept for the changes after the Windows results.
- 2.2, 2.3, 2.4: implemented with fakes, pushed with Recovery:Enabled=false. Not to be switched on before story 1.1, 2.5 and 3.2.
- 2027-01-01: H1 (U1) confirmed for the API by a production log: queries fail with "Error writing data to the connection" while GetInstance keeps the session. The message is already in the classifier; its HRESULT (U4) is still unknown.
- 2027-01-01: story 1.1 now uses Firebird 5 Classic and adds a second failure: only the Firebird process of our connection ends (message 010 on feature/api-troubleshooter). It must answer U2 (is level 1 enough) before 2.1 and 2.5 are finished. Recovery:Enabled stays false.
