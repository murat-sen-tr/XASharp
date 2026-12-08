# SQL Server XA feasibility

## Finding

A .NET 10 client can hand the cookie returned by SQL Server XA Start to an unmodified Microsoft.Data.SqlClient 8.0.0 data connection. Live rollback undid an insert, one-phase commit preserved it, and fresh control sessions recovered prepared branches. Tests read the marker rows through independent connections. This establishes branch-level feasibility on the tested Linux servers. A production transaction manager still needs a durable decision and recovery protocol.

## Source and binary contracts

Inspected on 8 December 2026. The current SqlClient development head was `3588ecf45ba00452a5a52edc03e8d085b70ef4b9`. For the implementation, the NuGet package repository commit and release tag both resolved to `4523605a9eaebd1f21ba222df5fd2a172e86ee89`. The runtime guard checks the loaded package version and the exact member types before opening either connection. [Current source snapshot](https://github.com/dotnet/SqlClient/tree/3588ecf45ba00452a5a52edc03e8d085b70ef4b9) and [SqlClient 8.0.0](https://www.nuget.org/packages/Microsoft.Data.SqlClient/8.0.0).

| Declaring type | Exact instance member | Use |
| --- | --- | --- |
| `Microsoft.Data.SqlClient.SqlConnection` | `internal Microsoft.Data.ProviderBase.DbConnectionInternal InnerConnection { get; }` | Read once per propagation to obtain the active internal session. |
| `Microsoft.Data.SqlClient.Connection.SqlConnectionInternal` | `protected void PropagateTransactionCookie(byte[] cookie)` | Invoke with the opaque bytes on enlist and null on delist. |
| `Microsoft.Data.SqlClient.Parser.TdsParser` | `internal void PropagateDistributedTransaction(byte[] buffer, int timeout, Microsoft.Data.SqlClient.Parser.TdsParserStateObject stateObj)` | Verified transitively. SqlClient supplies the timeout and physical parser state itself. |

The parser emits transaction-manager request 1 with a two-byte payload length. A null cookie emits length zero. SQL Server's enlistment environment-change response supplies the transaction descriptor used by subsequent requests. In SqlClient's public enlistment path, the driver obtains an export cookie and records the ambient transaction and enlistment flags separately. Calling the protected method alone bypasses the latter bookkeeping. This is why the prototype uses two unpooled connections with ambient enlistment disabled. [Connection accessor](https://github.com/dotnet/SqlClient/blob/4523605a9eaebd1f21ba222df5fd2a172e86ee89/src/Microsoft.Data.SqlClient/src/Microsoft/Data/SqlClient/SqlConnection.cs#L477), [cookie and export path](https://github.com/dotnet/SqlClient/blob/4523605a9eaebd1f21ba222df5fd2a172e86ee89/src/Microsoft.Data.SqlClient/src/Microsoft/Data/SqlClient/Connection/SqlConnectionInternal.cs#L2299-L2325), [ambient bookkeeping](https://github.com/dotnet/SqlClient/blob/4523605a9eaebd1f21ba222df5fd2a172e86ee89/src/Microsoft.Data.SqlClient/src/Microsoft/Data/SqlClient/Connection/SqlConnectionInternal.cs#L2840-L2857), [TDS writer](https://github.com/dotnet/SqlClient/blob/4523605a9eaebd1f21ba222df5fd2a172e86ee89/src/Microsoft.Data.SqlClient/src/Microsoft/Data/SqlClient/Parser/TdsParser.cs#L9847-L9940) and [descriptor handling](https://github.com/dotnet/SqlClient/blob/4523605a9eaebd1f21ba222df5fd2a172e86ee89/src/Microsoft.Data.SqlClient/src/Microsoft/Data/SqlClient/Parser/TdsParser.cs#L2767-L2809).

Microsoft JDBC head `fdf4f3274e19dbdefc816b704bf45332a71ee382` opens a second physical connection for control operations. Its Start implementation takes output argument 6 and passes it unchanged to `jtaEnlistConnection(byte[])`. The JDBC method sends TDS request 1, sets its client-side XA state and reapplies the JDBC isolation level. End executes the XP before sending a zero-length payload to delist. The .NET prototype uses the default session isolation and verifies a committable transaction before returning the connection. [JDBC control connection](https://github.com/microsoft/mssql-jdbc/blob/fdf4f3274e19dbdefc816b704bf45332a71ee382/src/main/java/com/microsoft/sqlserver/jdbc/SQLServerXAConnection.java#L48-L100), [XA operations](https://github.com/microsoft/mssql-jdbc/blob/fdf4f3274e19dbdefc816b704bf45332a71ee382/src/main/java/com/microsoft/sqlserver/jdbc/SQLServerXAResource.java#L411-L745) and [JDBC TDS writer](https://github.com/microsoft/mssql-jdbc/blob/fdf4f3274e19dbdefc816b704bf45332a71ee382/src/main/java/com/microsoft/sqlserver/jdbc/SQLServerConnection.java#L7608-L7669).

Npgsql head `dee1c6f383138ddf0e43d7674b5b4343df09a86c` registers a volatile participant with System.Transactions and uses PostgreSQL prepared transactions for phase two. On logical close the pool can retain an enlisted physical connector until completion. That requires explicit ownership of the connector. The mixed-system probe uses PostgreSQL prepared transactions directly and reconnects to resolve the known identifier. [Npgsql enlistment and close](https://github.com/npgsql/npgsql/blob/dee1c6f383138ddf0e43d7674b5b4343df09a86c/src/Npgsql/NpgsqlConnection.cs#L665-L795) and [PostgreSQL prepare and completion](https://github.com/npgsql/npgsql/blob/dee1c6f383138ddf0e43d7674b5b4343df09a86c/src/Npgsql/VolatileResourceManager.cs#L68-L151).

## SQL Server procedure contract

The procedures reside in master and use positional arguments. Every call begins with an integer status output and a Unicode diagnostic output. `OUT` below denotes an output parameter. The arguments are bound with SqlParameters. SQL Server supplies the cookie and unit-of-work bytes. The client only interprets the recovery XID list.

| Suffix after `xp_sqljdbc_xa_` | Remaining arguments in order |
| --- | --- |
| `init_ex` | XA component version OUT |
| `start` | global bytes, branch bytes, flags, cookie OUT, timeout seconds, format ID, version OUT, server major, instance-name length, instance-name bytes, engine bits, OS bits, explicit-timeout flag, UoW OUT |
| `end` | global bytes, branch bytes, success/fail flag, format ID, UoW OUT |
| `prepare`, `rollback`, `forget` | global bytes, branch bytes, format ID |
| `commit` | global bytes, branch bytes, one-phase flag or zero, format ID |
| `recover` | scan flags, packed XIDs OUT |

Live testing exposed two details hidden by JDBC's type conversions. SQL Server 2025 rejected a varchar diagnostic buffer and accepted nvarchar. Successful initialization returned SQL NULL for status, NULL for the diagnostic and version 7.0. An empty successful recovery scan also returned a NULL status and zero data bytes. JDBC's integer getter maps SQL NULL to zero. The .NET implementation accepts NULL with an empty diagnostic and propagates explicit XA errors. A rollback and a Forget on an unknown XID returned XAER_NOTA (-4). The SQL procedure return value is separate from its XA status output. [Microsoft JDBC bindings and status handling](https://github.com/microsoft/mssql-jdbc/blob/fdf4f3274e19dbdefc816b704bf45332a71ee382/src/main/java/com/microsoft/sqlserver/jdbc/SQLServerXAResource.java#L514-L688).

Application calls send format ID and the two opaque byte strings as separate arguments. Each recovery record contains a signed 32-bit little-endian format ID, one-byte global and branch lengths, then exactly those bytes. Records are concatenated without padding. Both components are limited to 64 bytes, and the global ID must be nonempty. Recovery equality includes all three fields. [JDBC recovery decoder](https://github.com/microsoft/mssql-jdbc/blob/fdf4f3274e19dbdefc816b704bf45332a71ee382/src/main/java/com/microsoft/sqlserver/jdbc/SQLServerXAResource.java#L837-L888).

## Executed verification

The final Release build used .NET SDK 10.0.105 and finished with zero warnings and zero errors. The Linux client ran .NET 10.0.13 arm64. Both SQL Server engines ran x64 under OrbStack. SQL Server 2025 CU9 reported build 17.0.5005.3 and SQL Server 2022 CU27-GDR reported 16.0.4305.5. PostgreSQL reported 18.3 on Linux arm64. Both SQL Server applications used the limited `xa_probe` login described in the setup guide. The core assembly's resolved package graph contains no ODBC, JDBC, Npgsql, Dapper or EF Core packages. The latter three are used in interoperability tests. SQL Server's bundled sqlcmd utility was used for administrative setup.

| Final run | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| macOS arm64, unit tests | 13 | 0 | 0 |
| Linux arm64, unit tests with networking disabled | 13 | 0 | 0 |
| Linux arm64, live integration cases excluding the Docker restart test | 17 | 0 | 0 |
| macOS arm64, live Docker restart test against SQL Server on Linux | 1 | 0 | 0 |
| Default run of the integration project with all opt-ins absent | 0 | 0 | 18 |

Before teardown, both SQL Server XA scans returned zero bytes and PostgreSQL reported zero prepared transactions. The three disposable containers were removed and their absence was verified.

The same 13 unit cases ran on both clients. The 18 distinct integration cases all ran live across the two selected runs. The default run demonstrates skip behavior. The basic sample also ran separately and reported Prepare, found its exact XID in Recover, and reported Commit.

| Scenario | What the test observed |
| --- | --- |
| Creation, propagation, SQL execution, rollback | A real insert on the returned connection disappeared after rollback. The connection reported a committable transaction while associated. |
| One- and two-phase commit | An independent session found the committed marker. Both commit and rollback of a previously prepared branch were exercised from a fresh control session. |
| Multiple SQL sessions and instances | Two concurrently active data sessions had different client connection IDs. SQL Server 2022 and 2025 each recovered only their own branch of a shared global ID and committed their marker. |
| Reuse, disposal and pool isolation | Reusing the control session produced a new physical data connection. Disposing the data connection early allowed an explicit failed End and rollback. While an XA branch was active, an ordinary one-slot pool returned its original connection with transaction state zero. |
| Concurrent isolation | Two branches wrote concurrently. Independent observation found only the marker from the committed branch. |
| Loss of the client process | The parent killed a writer after its prepare acknowledgement. A fresh resource recovered its XID, committed it, and verified the marker. |
| SQL Server restart | The test confirmed the container matched the SQL machine, that tempdb had a later creation time, and that the exact prepared XID survived. It committed via master and verified the marker through the application database. This was a container restart preserving storage. |
| EF Core and Dapper | EF Core SQL Server 10.0.12 saved a new entity asynchronously. An independent connection found it after two-phase commit. A Dapper 2.1.66 insert disappeared after rollback. |
| Response loss during Prepare | A loopback relay withheld the first server reply after sending the request. SqlClient raised an exception. A new session recovered the prepared branch and rolled it back. |
| Response loss during Commit | The same fault produced a client exception. Recovery no longer listed the XID, and the marker was committed. The row check established which outcome occurred. |
| SQL Server plus PostgreSQL | Both participants prepared a marker, exposed its identifier to new connections, and accepted the same explicit decision. Separate cases verified commit on both and rollback on both. PostgreSQL's final prepared-transaction count and marker-row count were zero. |
| Forget | The public method called the server XP. An unknown XID produced XAER_NOTA. A real heuristic outcome was not induced. |

### Failures encountered during validation

The initial control bindings used varchar and failed at initialization. Correcting the Unicode output and SQL NULL status handling enabled the branch tests. An initial PostgreSQL probe sent a bare BEGIN through Dapper's inferred stored-procedure mode and failed before preparing PostgreSQL. Sending an explicit SQL text command fixed it. Restarting the SQL container changed its network namespace, interrupting a PostgreSQL fixture that shared it. Reattaching the disposable fixture restored connectivity for the final run.

One restart attempt kept polling the previous ephemeral host port. With the branch unresolved, SQL Server logged DTC recovery error 3437 and database recovery error 3414, and marked the application database SUSPECT. In the isolated instance, the outstanding XID was rolled back through master and the server restarted to retry database recovery. The final implementation opens the XA control session in master, independently of the target database. The restart test also rediscovers a reassigned loopback port. The repeat passed using the limited login. An extended DTC outage can still block database recovery and require operator intervention.

The prototype first evaluated SqlClient 7.0.2. Its default restore reported NuGet advisories for a transitive dependency. The delivered solution uses the .NET 10 asset of 8.0.0, restored without those warnings. The final binary signature checks and live results above refer to 8.0.0.

### Outstanding evidence

Windows client execution, real heuristic Forget, large recovery scans, ungraceful server or storage loss, and high-availability failover remain unverified. The fault tests cover a lost response after delivery. The initial branch-level suite covered explicit decisions. Subsequent coordinator tests below cover the durable journal and multi-resource process crashes. System.Transactions durable enlistment remains untested. See [operating limits](known-limitations.md).

## Follow-up on durable branch outcomes

On 8 December 2026, the tracked-outcome implementation passed all four Linux arm64 acknowledgement-loss tests on SQL Server 2025 CU9 (17.0.5005.3) with READ_COMMITTED_SNAPSHOT enabled. Both full XID and numeric SQL transaction ID returned Unknown while a tracked branch was active or prepared, and reported its final state after phase two. In the final run, SQL transaction 4014 was rolled back and 4158 committed with the reply dropped. Neither appeared in the active transaction DMV after completion, and the XA scan returned zero bytes. The application records distinguished the outcomes. The Release build had zero warnings and errors. The default macOS run passed 13 unit cases and skipped all 20 opt-in cases. The live follow-up reran the four acknowledgement-loss cases. The other live scenarios are reported under the earlier verification above.

## Phase 4 coordinator evidence

On 8 December 2026, Linux arm64 clients ran against separate disposable SQL Server 2025 CU9 and PostgreSQL 18.3 processes under OrbStack. SQL Server used the limited application login and read-committed snapshot isolation. The PostgreSQL fixture used its database owner. The crash tests terminated the actual writer process and reopened its SQLite journal in another process. Each test checked both participant outcomes from fresh connections.

| Interruption or application condition | Observed result |
| --- | --- |
| Both branches active, only SQL Server prepared, or both prepared before the global decision | Recovery found both enlisted resources and no durable decision. It recorded rollback. Neither business row survived. |
| Commit durable before first delivery | Recovery read commit with zero acknowledgements and delivered it to both databases. Both rows survived. |
| SQL Server committed before its acknowledgement was journaled | Recovery confirmed the original XID against the SQL Server outcome tables and finished PostgreSQL. Both rows survived. |
| PostgreSQL committed before its acknowledgement was journaled | SQL Server already had its acknowledgement. PostgreSQL confirmed its existing marker. Both rows survived. |
| Another process tried to open the journal while both branches were prepared | Exclusive ownership denied the second opener. After the writer was killed, the new owner recovered and rolled back. |
| The application swallowed a PostgreSQL statement error after writing to both resources | PostgreSQL had no prepared GID when asked to prepare. This vetoed the commit and the already-prepared SQL Server branch rolled back. |
| EF Core and Npgsql completed normally | EF Core saved on the borrowed SqlConnection. The next lease returned the same physical SQL connection. A fresh connection on each database found its row after commit. |

The Release build completed with zero warnings and errors. The default macOS run passed 26 offline tests and skipped all 29 opt-in integration cases. The same 26 offline tests passed on Linux arm64. The Linux live run passed all 27 selected primary and mixed-database cases, including the nine coordinator tests. A separate Linux run passed the two-instance test on SQL Server 2022 and 2025. A framework-dependent Windows x64 publication produced the sample executable, SqlClient SNI and SQLite native binaries. Windows runtime execution remains unverified.

The first journal implementation allowed two owners in one macOS process. The final implementation holds an exclusive OS file handle throughout ownership. The regression test denies a second owner on both client systems, and the Linux integration test additionally verifies fencing between processes. The recovery service test exercises repeated lost replies while another participant confirms immediately. Journal access and host storage failures, failover between hosts and actual heuristic outcomes still require separate qualification. [Protocol and deployment assumptions](transaction-coordinator.md).

The first SQL Server 2022 restart run stopped before resolving its prepared branch. The server log showed that master accepted logins about four seconds before tempdb was recreated. The test had read the previous tempdb creation time. The incomplete disposable instance was removed. The corrected test polls for a later creation time within the startup deadline. On a newly provisioned SQL Server 2022 instance it recovered the exact XID, committed it and verified the row from a fresh connection. This test ran from macOS arm64 with Docker access.

Across the final three live selections, all 29 distinct integration cases passed. Before teardown, fresh scans on both final SQL Server instances returned status 0 and zero bytes of XIDs, PostgreSQL reported zero prepared transactions, and the three business probe tables contained no remaining test rows.

## Recovery during SQL Server branch registration

On 8 December 2026, four additional Linux integration tests covered the interval between journaling enlistment and handing a tracked SQL connection to the application. SQL Server 2025 CU9 used read-committed snapshot isolation and the application login had SELECT and INSERT on its outcome tables.

| Test condition | Observed result |
| --- | --- |
| Writer killed after journaling the participant, before XA Start | A fresh coordinator recorded rollback and reserved the exact XID with a null SQL transaction ID. A delayed tracked start failed at the registration primary key before the application received its connection. Repeated rollback confirmed the same outcome. |
| Writer killed after inserting its XA marker, before its registration could complete | A separate session held the registration key range. The test observed the uncommitted marker, killed the writer while the key was locked and released the lock. Recovery confirmed rollback. No XID remained prepared and no business row survived. The dirty read was confined to synchronizing the test. |
| Rollback delivered for an already committed tracked XID | The adapter rejected the conflicting decision. Both the numeric SQL ID and full XID still reported committed. |
| A marker was locked, then made visible without a matching registration | Both rollback attempts stayed unconfirmed. The adapter left the contradictory evidence intact and created no rollback reservation. |

The schema upgrade ran twice against the earlier definition. The two legacy registrations and one committed marker matched their original XIDs and numeric SQL IDs in both directions after migration. The fresh-install definition also accepted the upgrade. [Upgrade script](../sql/upgrade-branch-registration.sql).

| Linux arm64 .NET 10.0.13 verification | Result |
| --- | --- |
| Offline XA and coordinator suites | 26 passed. All 33 opt-in integration cases were skipped in this invocation. |
| Primary SQL Server and PostgreSQL live selection | 31 passed, including the four cases above. |
| Separate SQL Server 2022 and 2025 instances | 1 passed. Both participants recovered and committed their own branch of the same global ID. |
| SQL Server 2022 restart with a prepared branch | 1 passed. The Linux client requested a real restart of the disposable server, verified the new tempdb creation time, recovered the XID and committed its row. The host forwarded only the test's inspect and restart commands. |

All 33 distinct integration cases ran live on Linux. The Release build had zero warnings and errors. The final SQL Server XA scans returned zero bytes, PostgreSQL reported zero prepared transactions and the three business probe tables were empty. This run covered Linux clients and servers. Windows runtime execution, heuristic Forget and host storage loss remain unverified.

## Four databases under nested scopes

On 8 December 2026 the Linux arm64 .NET 10.0.13 client ran three additional xUnit cases against disposable SQL Server 2025 CU9 and PostgreSQL 18.3. Each case used a separate global transaction, four branch qualifiers, four application databases and four logins. All six `tx.Enter()` scopes joined the transaction created by the outer caller. The test checked the database, session login, effective user, server session ID and local transaction ID on every update. Each login lacked access to the other application database on the same engine.

| Case | Final observation through four independent connections |
| --- | --- |
| Commit | Five SQL Server and five PostgreSQL updates affected one row each. The order shipped three units, stock fell from ten to seven, billing recorded 108 paid after a discount of 12, and the ledger collected 108 with no outstanding receivable. |
| Inner scope veto | All ten updates succeeded and were visible within their branches. The outer commit saw the inner veto. Every business column in all four databases retained its initial value. |
| Final update rejected | The first nine updates succeeded. The tenth tried to collect 109 against 108 due and hit PostgreSQL check violation 23514. Even though the application caught it and requested commit, the ledger branch vetoed prepare. All four databases retained their initial values. |

Independent readers saw only the initial values before the global decision in all three cases. The journal recorded one decision and acknowledgements from all four branches. All three live cases and 27 offline tests passed. A separate opt-out run reported one skipped xUnit theory and zero passes. Post-test audits found no outstanding prepared branches or business rows. [Test source](../tests/XASharp.IntegrationTests/NestedScopeTests.cs) and [reproduction command](sqlserver-configuration.md#four-database-nested-order-scenario).

## Standard .NET TransactionScope on Linux

On 8 December 2026 the same order scenario ran with six standard `System.Transactions.TransactionScope` instances and one `TransactionScopeAdapter`. The .NET 10.0.13 Linux arm64 client ran against two SQL Server 2025 CU9 databases and two PostgreSQL 18.3 databases using four separate logins. All business connections came from `OpenConnectionAsync`. EF Core 10.0.12 executed the three parameterized order updates through the unchanged SQL Server provider. Dapper executed the other seven. Every update checked the session identity and serializable isolation. Independent connections checked prepared XIDs through SQL Server XA recovery and prepared GIDs through PostgreSQL's `pg_prepared_xacts`.

| Scenario | Prepared branches observed before the decision | Outcome verified from four new connections |
| --- | --- | --- |
| Every required scope voted complete | Orders, stock, billing, ledger | All ten updates committed. Billing paid and ledger cash both reached 108. |
| Settlement scope omitted its vote after ten successful updates | None | Root disposal raised `TransactionAbortedException`. All business columns retained their initial values. |
| Ledger rejected the tenth update with SQLSTATE 23514, caller caught it and completed the scopes | Orders, stock, billing | Ledger produced no prepared GID. Root disposal raised `TransactionAbortedException`. The three prepared branches rolled back and all business columns retained their initial values. |

The Release solution built with zero warnings and errors. Linux passed all three enabled live cases and all 35 offline tests (22 coordinator and 13 XA). The opt-out check reported one skipped theory and zero passes. Cleanup confirmed empty SQL Server and PostgreSQL prepared sets. The offline tests also exercised a lost phase-two reply followed by journal recovery, an application connection left open, a volatile prepare veto, concurrent first opens, competing ownership, suppression and independent scopes. The scope-specific live run did not inject process crashes or test Windows. [Adapter and usage](transaction-coordinator.md#systemtransactions-evaluation), [live test](../tests/XASharp.IntegrationTests/NestedScopeTests.cs) and [offline adapter tests](../tests/XASharp.Tests/TransactionScopeAdapterTests.cs).

The four-database fixture was rerun with closed `DbConnection` objects from per-resource data sources. All business writes called the standard `OpenAsync()` inside the ambient scope and in-branch reads also exercised synchronous `Open()`. The three Linux cases reproduced the commit and both rollback outcomes in the table, including the exact prepared-branch checks. Cleanup found no outstanding prepared branches. The same build passed 23 coordinator and 13 XA unit tests on Linux, with zero skipped. The connection lifecycle test checked cancellation before enlistment, refusal of a local `BeginTransaction()`, reopening in the same and a subsequent scope, stale commands and final disposal.

## Two services over HTTP on Linux

On 8 December 2026, four xUnit cases ran separate Kestrel processes for service A (SQL Server) and service B (PostgreSQL) with a .NET 10.0.13 Linux arm64 client. A had only the SQL Server login and B had only the PostgreSQL login. A forwarded a typed ledger write over HTTP to B. The test proxy checked the exact GID independently in PostgreSQL and replayed the prepare request before delivering or discarding its response.

| Case | Independently verified result |
| --- | --- |
| A completed its scope | One order with value 108 in SQL Server and one ledger entry with value 108 in PostgreSQL. Both journal acknowledgements present. |
| A omitted completion after B prepared | Neither database contained a business row. The global decision was rollback. |
| B prepared, the proxy dropped the response, phase two was unavailable | A returned HTTP 503 with a durable rollback decision and an outstanding B acknowledgement. B's GID remained prepared through a B restart. A reopened its original journal, delivered rollback and confirmed both participants. |
| A was killed while the proxy withheld the prepared vote | Both participants were already in the journal and the decision was still absent. After restarting the services, recovery recorded rollback and removed the prepared GID. Neither database contained a business row. |

The suite verified a repeated phase-two request, rejection of a delayed prepare on a finalized branch, and rejection of unauthenticated delivery. The final server audits found no pending SQL Server XA or PostgreSQL prepared branches. All four HTTP cases passed, with zero skipped. A separate opt-out check reported zero passed and one skipped theory. The Release solution built with zero warnings and errors. Both Linux offline suites passed (25 coordinator and 13 XA tests). The HTTP tests used loopback inside a Linux container, separate database containers, a single coordinator journal, and one call to B per global transaction. Multi-host TLS, coordinator storage loss, and service failover to a different database were not exercised. [Service integration and reproduction](http-participants.md) and [test code](../tests/XASharp.IntegrationTests/HttpServiceTests.cs).

The original four-database nested scope suite also passed all three live cases against fresh containers with this coordinator build. Both fixtures completed their prepared-branch and business-row cleanup checks.

## HttpClient handler and imported ScopeConnection

On 8 December 2026, five live HTTP cases passed on Linux arm64 with .NET 10.0.13, SQL Server 2025 CU9 and PostgreSQL 18.3. A sent its business request through an injected `HttpClient` with `AddTransactionEnlistment`. B's middleware ran its ordinary business endpoint, which opened a `ScopeConnection` from the participant's `DbDataSource`.

| HTTP scenario | Observation |
| --- | --- |
| Root scope completed | Independent readers found one order and one ledger entry, each for 108. Both participants acknowledged commit. |
| Root scope ended without completion | B had already prepared. Both participants acknowledged rollback and both databases had zero matching rows. |
| A received a real 201 response with its prepared vote removed | A returned 503. Both participants acknowledged rollback. |
| B's entire prepared response was lost and phase two was blocked | A journaled rollback with B's acknowledgement pending. The GID survived restarting B. A reopened its original journal and delivered rollback. |
| A was killed while its proxy held B's prepared response | The journal contained two participants and no decision. Recovery recorded rollback, obtained both acknowledgements and cleared the prepared GID. |

Before forwarding the vote, the proxy checked the exact GID using an independent PostgreSQL session. Replaying the same business request returned the original 201 and receipt bytes. Changing its payload returned 409. The fixture's final audits found zero outstanding prepared branches on either server. The HTTP opt-out check separately reported zero passed and one skipped theory. The coordinator and SqlClient XA unit suites passed 27 and 13 tests respectively, including request isolation and rejection of escaped connections. The Release build had zero warnings and errors. [Linux tests](../tests/XASharp.IntegrationTests/HttpServiceTests.cs) and [integration instructions](http-participants.md).

The same logical connection implementation also passed all three four-database regression cases on Linux. Ten updates committed together when all scopes completed. The incomplete inner scope and the failing final update each rolled back all four databases.

## Multiple HTTP calls on one PostgreSQL branch

On 8 December 2026, seven HTTP integration cases passed with separate A and B processes on Linux arm64, .NET 10.0.13, SQL Server 2025 CU9 and PostgreSQL 18.3. Every order in the fixture sent two business POSTs, using sequence numbers 1 and 2 and a single journaled B branch. B opened and disposed a logical connection in each request. The observer matched the backend PID and PostgreSQL transaction ID across successful writes. At prepare it found that same transaction ID under the branch GID. Neither business response exposed a prepared vote.

| Scenario | Result observed through independent connections |
| --- | --- |
| Complete after recording and collecting a receivable of 108 | SQL Server contained one order for 108. PostgreSQL contained one ledger row with 108 collected, zero receivable and one posting. |
| Second POST attempted to collect 109 | PostgreSQL rejected the constraint violation. A caught HTTP 422 and called `Complete()`. The journal recorded rollback and both databases contained zero matching rows. |
| Both POSTs succeeded and A omitted completion | Both databases rolled back and B never received a prepare request. |
| B restarted between POSTs | The restarted process rejected replay of the first POST and refused the second. A rolled back. |
| The prepare response omitted its vote, was lost during a phase-two outage, or was withheld while A was killed | All three cases rolled back. In the two restart cases, B retained the prepared GID until A recovered from its original journal and obtained both acknowledgements. |

The Linux fixture verified replay of the most recent business operation and repeat prepare delivery. The four-database nested-scope regression suite also passed all three cases. Final SQL Server XA and PostgreSQL prepared-branch scans were empty in both fixtures. All 42 offline tests passed, including a five-call coordinator case and a concurrent-send veto. The separate HTTP opt-out run reported zero passed and one skipped theory. The Release solution built with zero warnings and errors. [Service example](../samples/XASharp.Samples.HttpOrderServices/Program.cs), [test source](../tests/XASharp.IntegrationTests/HttpServiceTests.cs) and [deployment and recovery contract](http-participants.md).

## SqlClient 6.1.x

The driver guard also accepts SqlClient 6.1.6 (`b862260e80dd3d159b812cbe5c51b933fe348afe`) and 6.1.7 (`efca28cabb8d13fe0b0afd277bf6ff66eb8231e5`), the line EF Core 10 applications use. The cookie path is the same as in 8.0.0, but 8.0.0 moved the types into sub-namespaces.

| Role | 6.1.6 and 6.1.7 | 8.0.0 |
| --- | --- | --- |
| Active session | `SqlConnection.InnerConnection` | same |
| Cookie method | `Microsoft.Data.SqlClient.SqlInternalConnectionTds.PropagateTransactionCookie(byte[])`, protected override of an abstract base method | `Microsoft.Data.SqlClient.Connection.SqlConnectionInternal.PropagateTransactionCookie(byte[])` |
| TDS writer | `Microsoft.Data.SqlClient.TdsParser.PropagateDistributedTransaction(byte[], int, TdsParserStateObject)` | same signature in `Microsoft.Data.SqlClient.Parser` |

Both cookie methods call `_parser.PropagateDistributedTransaction(cookie, ConnectionOptions.ConnectTimeout, _parser._physicalStateObj)`. The 6.1.6, 6.1.7 and 8.0.0 `PropagateDistributedTransaction` bodies are identical apart from whitespace. The member signatures were read from the unix and win `net8.0`/`net9.0` runtime assets of both 6.1 packages. [6.1.6 cookie override](https://github.com/dotnet/SqlClient/blob/b862260e80dd3d159b812cbe5c51b933fe348afe/src/Microsoft.Data.SqlClient/netcore/src/Microsoft/Data/SqlClient/SqlInternalConnectionTds.cs#L1227-L1230).

On 8 December 2026, a macOS arm64 client (SDK 10.0.105, runtime 10.0.5) ran 19 live SQL Server cases against one disposable SQL Server 2025 CU9 (17.0.5005.3, x64) container. The container used the limited `xa_probe` login and READ_COMMITTED_SNAPSHOT. The cases were `BranchTests`, `LostReplyTests`, `TrackedRollbackTests` and `RestartTests`. Each run was built with `-p:XaSqlClientVersion=[<version>]`, and the restore graph resolved only that SqlClient version. After each run, the XA recover scan returned zero bytes.

| SqlClient | Offline (Xa / coordinator) | Live SQL Server XA |
| --- | ---: | ---: |
| 6.1.6 | 13 / 29 passed | 19 passed |
| 6.1.7 | 13 / 29 passed | 19 passed |
| 8.0.0 | 13 / 29 passed | 19 passed |

The unit test `LoadedProviderHasExpectedCookieMethods` checks that the loaded `InformationalVersion` matches the build property. Covered paths:

- Start, End, one-phase commit, Prepare, then commit or rollback from a fresh control session.
- Recover after the client process was killed, and after a SQL Server container restart.
- EF Core 10.0.12 and Dapper on the returned connection.
- Lost Prepare and Commit replies, and tracked-outcome reads.
- Tracked rollback reconciliation.

Not run with 6.1.x: the coordinator, PostgreSQL, two-instance and HTTP fixtures. Also not tested: Linux and Windows clients, and the `net462` asset.

### Package compiled against 6.1.6

The 6.1 packages ship assembly version 6.0.0.0 and 8.0.0 ships 8.0.0.0. A library compiled against 8.0.0 therefore cannot load in a 6.1 application. XASharp is now compiled against 6.1.6, and the package declares `Microsoft.Data.SqlClient [6.1.6, 8.0.0]`. Its assemblies reference 6.0.0.0, which also binds to 8.0.0.0 at run time.

For a packed `0.1.0-sqlclient61.3` build, three separate console applications were restored from a local feed. One used the package default (6.1.6). The other two referenced SqlClient 6.1.7 and 8.0.0 directly. Each one printed the loaded SqlClient build and the reference held by `XASharp.SqlServer.Xa`, which was 6.0.0.0 in all three. Each then ran this sequence twice against SQL Server 2025 CU9:

1. `XaResource.Open`, `Start`, insert, `End`, `Prepare`.
2. From a fresh control session, `Recover` found the XID.
3. The application sent `Commit` in one pass and `Rollback` in the other.
4. An independent reader saw one row after the commit and none after the rollback.

All three passed. The final XA recover scan returned zero bytes.

SqlClient 6.1.6 and 6.1.7 depend on `System.Security.Cryptography.Pkcs` 9.0.11, which has advisories GHSA-846f-f764-76mx (high) and GHSA-2fmv-rv2c-59x7 (moderate). Both are fixed in 9.0.21. The package references Pkcs 9.0.23. SqlClient 8.0.0 already requires Pkcs 10.0.15 or later, so the 8.0.0 builds omit that reference. With this, the Release build of each of the three versions has zero warnings and errors.
