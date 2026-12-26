using OrderSaga.Setup;

var directory = args is [var path] ? path : LocalSecrets.FindDefaultDirectory();
var created = LocalSecrets.Create(directory);

Console.WriteLine(created
    ? $"Segredos locais criados em {directory}. Agora rode: docker compose up --build"
    : $"Os segredos já existem em {directory}. Nada foi alterado.");
