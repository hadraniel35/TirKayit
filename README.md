# Tir Kayit Sistemi

Bu repo, sirket veya kisiye ozel veri icermeyen temiz bir kopyadir.

Uygulama, tir ve sevkiyat kayitlarini web arayuzu uzerinden yonetmek icin hazirlanmistir.

## Temizlik Durumu

- Gercek kullanici kayitlari kaldirildi.
- Gercek sevkiyat ve arsiv verileri kaldirildi.
- Sirket adi, kisi adlari, ozel klasor yolları ve IP bilgileri kaldirildi.
- Uygulama ilk calistiginda bos veriyle acilir.

## Varsayilan Giris

Uygulama ilk acilista otomatik olarak tek bir yonetici hesabi olusturur.

- Kullanici adi: `admin`
- Parola: `Admin.123!`

Ilk giristen sonra sifrenin degistirilmesi onerilir.

## Veri Dosyalari

- `Data/users.json`: kullanici kayitlari
- `Data/shipments.json`: sevkiyat ve arsiv kayitlari

Her iki dosya da temiz kopyada bos olarak birakilmistir.

## Calistirma

```powershell
dotnet restore
dotnet run
```

Uygulama varsayilan olarak `http://0.0.0.0:5078` adresinde dinler.

## Gelistirme Notlari

- Kaynak kod ana olarak `Program.cs` icindedir.
- Proje `.NET 8` ile calisir.
- Git reposuna derleme ciktisi ve yerel veri artigi eklenmemelidir.
