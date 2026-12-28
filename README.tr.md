# XASharp

[English](README.md)

XASharp, farklı sunucularda ve servislerde yapılan veritabanı yazımlarını .NET `TransactionScope` altında iki aşamalı commit (2PC) ile koordine eden bir .NET 10 prototipidir. Örneğin sipariş servisi SQL Server’a sipariş yazabilir ve ayrı bir muhasebe servisine iki HTTP isteği göndererek PostgreSQL’de alacak kaydını açıp tahsil edebilir. Her iki servisin yazımları aynı işlem kararına bağlıdır.

Koordinatör .NET uygulamasının içinde çalışır. Bu sayede Linux uygulama sunucusuna MSDTC kurmak gerekmez. SQL Server ise kendi XA dalını sunucudaki DTC bileşeniyle yönetir. [SQL Server yapılandırması](docs/sqlserver-configuration.md#sql-server)

## Kurulum

İşleme katılan her .NET 10 uygulamasına veya servisine **XASharp** paketini ekleyin. Koordinatör, SQL Server XA, PostgreSQL, `TransactionScope` ve HTTP desteği bu tek paketle gelir.

```sh
dotnet add package XASharp --version 0.1.0-preview.5
```

Önceki `0.1.0-preview.1` sürümünden geçiyorsanız ayrı `XASharp.*` paket referanslarını kaldırıp projede yalnızca `XASharp` referansını bırakın. Mevcut `using` bildirimleri çalışmaya devam eder. `0.1.0-preview.2` sürümünden geçerken NuGet'in artık varsayılan olarak SqlClient 6.1.6 kurduğunu unutmayın; 8.0.0'da kalmak için SqlClient 8.0.0'ı doğrudan referans alın. Uygulamayı framework-dependent olarak dağıtıyorsanız sunucuda ASP.NET Core 10 çalışma zamanı gerekir. [Veritabanı kurulumu ve ilk işlem](docs/getting-started.md) · [NuGet paketi](https://www.nuget.org/packages/XASharp)

## Bir işlem iki servisi nasıl kapsar?

1. Sipariş servisi A, bir `TransactionScope` açar. SQL Server için yapılandırılmış veri kaynağından açtığı bağlantı XA dalına katılır.
2. A’nın yapılandırılmış `HttpClient` istemcisi, muhasebe servisi B’ye işlem kimliğini, dal kimliğini ve istek sıra numarasını taşır. B, kendi kimlik bilgileriyle PostgreSQL bağlantısını açar. Aynı daldaki ikinci istek ilk yazımı görebilir.
3. Uygulama bağlantıları kapatıp `Complete()` çağırır. Kök kapsam kapanırken koordinatör SQL Server ve B’den hazırlama oyu alır. B, o ana kadarki işlemleri PostgreSQL’de hazırlar. İş isteğine gelen başarılı HTTP yanıtı yalnızca o isteğin alındığını ve işlendiğini bildirir.
4. Gerekli oyları alan koordinatör commit kararını SQLite günlüğüne kalıcı olarak yazar. Ardından kararı katılımcılara iletir. Bir yanıt kaybolursa aynı işlem ve dal kimlikleriyle eksik teslimatı tekrarlar. Kesinti karar yazılmadan önce olmuşsa kurtarma rollback kararı verir.

İki veritabanına aynı süreç erişiyorsa her biri için `TransactionScopeAdapter.CreateDataSource` ile bir veri kaynağı oluşturmak yeterlidir. Her bağlantı kapsam içindeki `Open()` veya `OpenAsync()` çağrısında katılır. HTTP kullanılan modelde .NET kapsamının sahibi A’dır. B, gelen dalı yalnızca ilgili istek içinde kullanır. İş yerel bir işlemle başlayıp ikinci veritabanı sonradan gerekirse açık işlem `EnlistLast` ile son kaynak olarak katılır; öteki dallar hazırlanır, karar onun commit’iyle verilir. [Son kaynak](docs/transaction-coordinator.md#let-an-open-local-transaction-decide) · [Koordinatör örneği](docs/transaction-coordinator.md) · [İki servisin çalışan örneği](samples/XASharp.Samples.HttpOrderServices/Program.cs)

## Kaynak koddan çalıştırma

Depo kökünde .NET 10 SDK ile çalıştırın. İlk derleme için NuGet paketlerine erişim gerekir.

```sh
dotnet build XASharp.sln -c Release
dotnet test XASharp.sln -c Release --no-build
```

Canlı test seçenekleri kapalıyken sürücü ve koordinatörün birim testleri çalışır. Entegrasyon projesi atlanan testleri ayrıca raporlar.

Python 3, Linux amd64 konteynerlerini çalıştırabilen Docker ve .NET 10 SDK bulunan bir makinede aşağıdaki komutlar geçici veritabanlarını hazırlar. `ACCEPT_EULA=Y` SQL Server Developer konteynerinin lisans koşullarını kabul eder.

```sh
# Dört veritabanında iç içe kapsamlar
ACCEPT_EULA=Y python3 tests/XASharp.IntegrationTests/fixtures/run_nested_scopes.py

# Ayrı süreçlerdeki sipariş ve muhasebe servisleri
ACCEPT_EULA=Y python3 tests/XASharp.IntegrationTests/fixtures/run_nested_scopes.py --http-services
```

İlk örnekte on güncelleme birlikte tamamlanır. Bir iç kapsamın onayı eksikse veya son tahsilat reddedilirse dört veritabanında da ilk değerler korunur. İkinci örnekte 108 tutarındaki alacağa karşılık 109 tahsil edilmeye çalışıldığında, ilk HTTP isteği başarılı olmuş olsa bile sipariş ve muhasebe yazımları geri alınır. [Dört veritabanı senaryosu](docs/sqlserver-configuration.md#four-database-nested-order-scenario) · [HTTP doğrulama sonuçları](docs/feasibility-report.md#multiple-http-calls-on-one-postgresql-branch)

## İlk katkıcı için kurtarma deneyi

HTTP örneği, hazırlama oyu yoldayken koordinatörü durdurur ve özgün günlükle yeniden başlatır. Yedi senaryonun tamamı geçtiğinde testler, kurtarılan kararı ve katılımcıların durumunu bağımsız bağlantılarla kontrol etmiş olur. Kesinti anını kendiniz seçmek için adım adım kılavuzdaki yazıcıyı çalıştırın ve kurtarmayı ikinci süreçten başlatın. Karar yazılmadan önce durdurulan işlemde iki veritabanında da sıfır satır, commit kararı yazıldıktan sonra durdurulan işlemde her birinde bir satır görmelisiniz. [Komutlar ve doğrulama sorguları](docs/recovery-walkthrough.md)

## Kullanım sınırları ve belgeler

SQL Server tarafı doğrulanmış `Microsoft.Data.SqlClient` sürümlerinin özel üyelerine bağlıdır: 6.1.6, 6.1.7 ve 8.0.0. Paket varsayılan olarak 6.1.6 kurar. 6.1.7 ya da 8.0.0 için SqlClient'ı doğrudan referans alın. Diğer sürümler bağlantı açılmadan reddedilir. Kurtarma, özgün SQLite günlüğüne ve aynı yazılabilir katılımcı veritabanlarına erişim gerektirir. Günlüğü bir süreç sahiplenir. Canlı deneyler belirli Linux yapılandırmalarını kapsar. [Teknik sınırlar](docs/known-limitations.md)

| İhtiyaç | Belge |
| --- | --- |
| Ürün kapsamı, kullanıcı hikâyeleri ve kabul ölçütleri | [PRD](docs/PRD.md) |
| Bir .NET projesine ekleme ve veritabanlarını hazırlama | [Başlangıç kılavuzu](docs/getting-started.md) · [Kurulum ve yetkiler](docs/sqlserver-configuration.md) |
| Kesinti sonrası kalıcı kararı ve satırları doğrulama | [Kurtarma deneyi](docs/recovery-walkthrough.md) |
| Günlüğü ve sonuç tablolarını tamamlanmış işlerden temizleme | [Tamamlanmış işlerin temizliği](docs/transaction-coordinator.md#purge-finished-transactions) |
| Test kapsamını inceleme ve katkıda bulunma | [Türkçe TransactionScope test eşlemesi](docs/transactionscope-test-map.md) · [Katkı kılavuzu](CONTRIBUTING.md) |

## Lisans

XASharp, [Apache Lisansı 2.0](LICENSE) ile yayımlanır.
