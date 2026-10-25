# Stronghold 분석과 독립 vault 설계

과거 사용자 호환을 요구하지 않는다는 설계 지시에 따라 **IOTA snapshot reader,
Stronghold command facade, 기존 password/salt format의 호환 구현은 만들지 않는다.**
그러나 Stronghold가 제공하던 “비밀을 저장하고 비밀을 밖으로 꺼내지 않은 채 연산한다”는
목적은 독립 vault에서 명시적으로 다룬다. Rust 제거를 위해 비밀을 평문 JSON으로
저장하는 대체는 성립하지 않는다.

## 현재 알고리즘을 따라간 결과

[`native/stronghold.rs`](../../native/netwiv-native/src/stronghold.rs)는
snapshot path별 Stronghold·SnapshotPath·KeyProvider를 map으로 유지한다.
initialize는 password와 32-byte salt로 key를 만들고, 기존 파일이 있으면 load한다.
save/일부 destroy 경로에서 commit한다. client/store/vault를 나눠 접근한다.

현재 rust-argon2 2.1.0의 default는 Argon2id v1.3, memory 19 MiB,
time cost 2, lanes 1, output 32 bytes다. 여기서 일반적인 Argon2 default를
추정하면 파일의 key를 잘못 만들게 된다.
이 값은 현행 분석 사실이며 새 vault의 정책으로 자동 승계하지 않는다.

현재 노출 procedure는 SLIP10Generate/Derive, BIP39Generate/Recover,
PublicKey(Ed25519/X25519), Ed25519Sign이다.
generic/counter location을 IOTA Location으로 변환하고 secret은 vault 안에 넣는다.
store는 secret vault와 다른 임의 데이터·lifetime 경로다.

내부 snapshot은 단순 “AES로 암호화한 JSON”이 아니다.

1. iota_stronghold의 snapshot state와 client keys/DB를 bincode로 직렬화.
2. client state 일부를 별도 key로 암호화해 snapshot map에 보관.
3. engine snapshot에서 LZ4 계열 compression 적용.
4. `crypto::keys::age`로 ciphertext 생성.
5. 파일에 `PARTI` magic과 version `[3,0]`을 앞에 쓰고 임시 sibling file에 저장.
6. sync 후 rename하여 commit.

stronghold-runtime은 보호된 메모리와 암호화된 데이터 수명에 관여한다.
C# byte[]와 GC만으로 같은 memory-hardening 보장을 얻는다고 주장할 수 없다.
이 차이는 새 제품의 보안 모델에서 분명히 드러내야 한다.
[정확한 파일과 package 식별](10-sources.md#stronghold).

## 선택한 대체 경계

```text
NetWiv.Security.Vault (C#)
  - authorization / vault session / transactions
  - opaque SecretHandle / allowed operations
  - versioned storage framing / atomic commit
  - bounded parsing / key lifecycle / no secret logging
          |
          +-> audited non-Rust crypto ABI (초기 선택: libsodium)
          +-> OS credential store (optional key wrapping)
```

OS keystore만 사용하면 portable encrypted vault·procedure 모델과 다르다.
반대로 새 암호 알고리즘을 구현하는 것은 유지보수와 검토 비용이 너무 크다.
초기 설계는 **libsodium C ABI + .NET 소유의 vault format과 권한 모델**이다.
정확한 native library 버전·배포 RID·license·security update 정책은 구현 첫 단계에서
pin한다. 현재 머신에 있는 library를 그대로 제품 의존으로 채택하지 않는다.

libsodium은 .NET 기반 “툴체인 조율”을 깨는 Rust runtime이 아니다.
하지만 네이티브 dependency가 남는다는 사실은 명시한다.
순수 managed primitive로 교체하려면 constant-time·AOT·보안 검토가 동등하게
확인된 구현이 있어야 하며, 직접 만든 crypto를 기본 선택으로 삼지 않는다.

## 새 API

```csharp
// 계약 예시; 구현이 아님
await using var vault = await vaults.OpenAsync(vaultId, unlock, cancellationToken);
SecretHandle key = await vault.GenerateSigningKeyAsync(KeyAlgorithm.Ed25519, cancellationToken);
ReadOnlyMemory<byte> publicKey = await vault.GetPublicKeyAsync(key, cancellationToken);
ReadOnlyMemory<byte> signature = await vault.SignAsync(key, message, cancellationToken);
await vault.CommitAsync(cancellationToken);
```

SecretHandle은 vault ID, slot generation, operation policy에 묶는다.
arbitrary record path로 private key를 읽는 일반 메서드는 제공하지 않는다.
서명·파생·공개키 추출처럼 허용한 연산만 수행한다.
public key/signature는 일반 byte memory여도 되지만 secret은 별도 unmanaged
zeroable buffer에서 짧게 사용한다. double-dispose와 use-after-close는 거절한다.

브라우저에는 password·raw secret import/export를 기본 노출하지 않는다.
앱 backend가 explicit capability로 필요한 operation만 연결한다.
전체 채택 기능을 대체하는 구현에서는 BIP39/SLIP10도 선택형 vault 패키지 안에
포함한다. English BIP39 mnemonic, 호출자가 NFKD 정규화한 UTF-8 passphrase,
Ed25519의 hardened SLIP10 파생, Ed25519 서명과 X25519 공개키를 typed handle로
제공한다. 브라우저 command facade나 기존 snapshot reader는 복원하지 않는다.
실제 계약과 알려진 벡터 검사는 [vault 안내](../../src/NetWiv.Security.Vault/README.md)를
따른다. 표준 벡터 통과는 독립적인 암호 보안 감사와 동일하지 않다.

## 파일과 transaction 설계

새 파일은 기존 snapshot과 혼동하지 않는 magic/version을 사용한다.
최소 구조는 format version, KDF algorithm/parameters, salt, encrypted payload,
authentication metadata다. v1은 단일 snapshot commit으로 시작해 journal/LSM 같은
복잡한 DB를 새로 만들지 않는다.

1. header 파싱에서 전체 길이·version·KDF resource 상한을 먼저 확인한다.
2. Argon2id로 unlock key를 유도한다. KDF parameter는 파일마다 저장하되
   공격적인 memory/time cost를 무제한 실행하지 않는다.
3. key separation으로 wrap/data 목적을 구분한다. 같은 key/nonce의 재사용을 금지한다.
4. libsodium의 검증된 authenticated encryption/secretstream 구성요소로 payload를
   암호화한다. 자체 streaming AEAD framing을 발명하지 않는다.
5. 파일 header의 의미 있는 값은 authentication에 묶고 최종 stream tag를 검증한다.
6. 출력 파일은 동일 directory의 exclusive temp file로 쓰고 flush 후 atomic replacement.
   OS별 rename/replace의 실패·durability 차이를 검증한다.
7. reader는 authenticated final state만 publish한다. truncation, wrong password,
   unsupported version은 원본을 수정하지 않고 실패한다.

구체적 binary layout·algorithm ID와 KDF 기본 비용은 보안 설계 검토 및 vector가
준비된 뒤 확정한다. 이 문서는 아직 wire-format specification이 아니다.
storage schema를 먼저 public API로 고정하지 않는다.

단일 vault에 한 writer만 허용하고 transactions는 generation 기반으로 직렬화한다.
동일 파일을 두 프로세스가 열면 OS lock 정책에 따라 명확하게 거절한다.
자동 last-writer-wins와 secret loss를 허용하지 않는다.
rollback attack 방어는 authenticated encryption만으로 해결되지 않는다.
필요하면 OS keystore의 별도 monotonic state를 포함한 threat model이 필요하며,
portable offline 파일에 rollback 방지까지 보장한다고 주장하지 않는다.

## 메모리와 threat model

- 비밀 입력은 immutable string을 피하는 backend API로 설계한다.
  managed 및 JS 경계를 지난 비밀의 모든 복사본을 지웠다고 주장하지 않는다.
- native secure allocation/zeroing을 사용하고 failure path도 zero한다.
  OS memory lock은 실패할 수 있으므로 보장 수준과 failure policy를 명시한다.
- crash dump, 동일 권한 debugger, compromised application은 이 vault API만으로
  완전히 방어할 수 없다.
- secret operation은 UI queue에서 실행하지 않는다. bounded worker와 operation lease를 사용한다.
- dispose는 새 연산 차단 → in-flight operation 종료 → zero/release 순서다.

## 구현 gate

공식 crypto known-answer vectors, 잘못된 tag·nonce·header·password·truncation,
oversized KDF·payload, cancellation during commit, crash 전후 원본 무결성,
동시 open/write, handle 재사용, wrong-vault access, NativeAOT 세 RID를 확인한다.
BIP39/SLIP10은 해당 표준 vectors와 snapshot 재개 후 handle 연산을 별도로 검증한다.
현재 Rust snapshot과 바이트 비교나 자동 변환은 이 gate에 포함하지 않는다.
구현 전 libsodium 공식 문서·선택 버전 API를 재확인해야 하며
이 설계는 암호 구현의 보안 검토를 대체하지 않는다.

## 암호 구성의 1차 자료

키 유도는 [libsodium pwhash](https://doc.libsodium.org/password_hashing/default_phf),
buffer 소유권과 zeroing은 [secure memory](https://doc.libsodium.org/memory_management),
stream 인증은 [secretstream](https://doc.libsodium.org/secret-key_cryptography/secretstream)을
기준으로 한다. 이 라이브러리의 API를 사용하는 설계이며 자체 암호 primitive 제안이 아니다.
