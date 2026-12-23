# Externí zdroje tokenů

Konektory TeamCity a Jira mohou načíst Bearer token při každém použití přímo z externího zdroje. Broker si v tomto režimu nevytváří druhou kopii v lokálním trezoru. Použití vyžaduje dva shodné záznamy.

1. V registru použijte [profil API](CONNECTORS.md) s `credentialKind` nastaveným na `Token`. Do objektu `api` přidejte `"externalSource": "ci"` a nastavte `"credentialReference": "project/read"`. Odkaz zde označuje cestu v externím trezoru.
2. V adresáři `CB_HOME` vytvořte správcovský soubor `external-sources.json`. Omezte právo zápisu na správce brokeru. Soubor se načítá při startu a není součástí exportu trezoru. Uvedené hodnoty musejí přesně odpovídat profilu včetně velikosti písmen. Externí přístup vyžaduje jeden konkrétní klientský účet, jedno prostředí, operaci a cíl.

## HashiCorp Vault KV v2

```json
{
  "ci": {
    "provider": "hashicorp-kv2",
    "resourceId": "ci/prod/build",
    "endpoint": "https://ci.example.invalid",
    "environment": "Prod",
    "clientId": "paired-client",
    "operation": "teamcity.builds.latest",
    "target": "Example_Build",
    "reference": "project/read",
    "vaultUrl": "https://vault.example.invalid/v1/secret/data"
  }
}
```

Spouštěcímu procesu brokeru předejte v `CB_HASHICORP_TOKEN` token Vaultu s minimálním oprávněním číst danou cestu. Nevkládejte ho do registru, CLI argumentů ani globálního prostředí účtu. Broker při startu odstraní proměnnou ze svého prostředí. Pro uvedený příklad čte [KV v2](https://developer.hashicorp.com/vault/api-docs/secret/kv-v2) přes GET na `/v1/secret/data/project/read` a očekává hodnotu v `data.data.token`. Nepředává přihlašovací údaj Vaultu cílovému serveru. Obnovu a odvolání tokenu spravujte v externím trezoru.

## Lokální CLI a Vaulter

Typ `vaulter-cli` je obecné rozhraní pro lokální nástroj, který dokáže vydat token na standardní výstup. Skutečné příkazy konkrétního Vaulteru zatím nebyly ověřeny. V předchozím objektu ponechte stejné vazby, vynechte `vaultUrl` a použijte tyto položky. Argumenty jsou příkladem rozhraní testovacího adaptéru.

```json
{
  "provider": "vaulter-cli",
  "executable": "C:\\Tools\\VaultBridge.exe",
  "sha256": "<64 hexadecimálních znaků schváleného souboru>",
  "arguments": ["read", "{reference}"]
}
```

- Použijte samostatný důvěryhodný program s absolutní cestou v adresáři chráněném proti zápisu. Otisk ověřte proti důvěryhodnému zdroji. Po aktualizaci programu je potřeba aktualizovat schválený otisk.
- Zástupný argument `{reference}` se nahradí jako celek. Broker nepoužívá shell. Nekonfigurujte interpret příkazů. Do argumentů nikdy nepatří tajné hodnoty.
- Nástroj musí ověřit přístup vlastní cestou, například přes odemčenou místní službu. Standardní vstup je uzavřený. Výstup musí obsahovat jediný token v UTF-8 bez mezer a bez uvozovek, maximálně 16 KiB, s volitelným koncem řádku.
- Při neshodě otisku, změně cíle, chybě programu nebo nepodporovaném formátu se přístup zamítne. Broker nezkouší jiný zdroj.
