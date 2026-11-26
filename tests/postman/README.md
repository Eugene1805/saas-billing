# Pruebas Postman / Newman para `saas-billing`

1. Levantar `saas-billing` (configurando `JWT_PUBLIC_KEY_PEM` en `.env` con la clave pública RSA exportada de `saas-identity`):

```powershell
cd saas-billing
docker compose up -d --build
```

2. Generar entorno temporal con tokens RS256 firmados por la clave privada de prueba local:

```powershell
node tests/postman/mint-rs256-tokens.mjs `
  --private-key ..\jwt-private.pem `
  --base-url http://billing-api:8080 `
  --out tests/postman/.tmp-billing-env.json
```

3. Ejecutar la colección automatizada contra el stack Docker vivo:

```powershell
docker run --rm --network saas-billing_default `
  -v "${PWD}/tests/postman:/etc/newman:ro" `
  postman/newman:alpine run /etc/newman/Vital.Billing.postman_collection.json `
  -e /etc/newman/.tmp-billing-env.json
```

Nota: como las hojas `COBRADA` y los cortes `CONFIRMADO` son inmutables por regla de negocio (`CU-20 A5`, `CU-22 A4`), el flujo completo sobre `Enc0104_1` se ejecuta limpio en CI (sobre PostgreSQL efímero) o tras `docker compose down -v && docker compose up -d --build`.
