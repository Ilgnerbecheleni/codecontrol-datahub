namespace CodeControl.Infrastructure.Licensing;

/// <summary>
/// Chave pública (ECDSA P-256, SubjectPublicKeyInfo em Base64) que confere as licenças. A chave privada
/// correspondente nunca entra no repositório nem no executável: quem emite licenças gera o par com
/// <c>tools/CodeControl.LicenseTool keygen</c>, que regrava este arquivo, e recompila o produto.
/// A chave abaixo é provisória (a privada foi descartada): até o keygen, só valem avaliação e FREE.
/// </summary>
public static class LicensePublicKey
{
    public const string Value = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEjEUq/SSnyHqtfwQEHHcaGgBS1qic5oPdkgsCpLNQlh6zKWhhAJwBI46bKZr8VDjyqDtX1bTMwmS7RsD+pGccSw==";
}
