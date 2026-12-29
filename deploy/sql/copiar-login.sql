/*
  Copia os logins SQL de um banco para outro servidor, com a mesma senha e o mesmo SID (SDD secao 41).
  1. Rode no SQL primario atual, como sysadmin. Este script SO LE: nada muda aqui.
  2. Copie a coluna "comando" do resultado e rode em cada SQL que pode virar primario.
  O resultado contem o hash da senha: nao envie por mensagem nem guarde em arquivo.
  O login "sa" nao aparece: se o site usa "sa", a senha dele precisa ser igual nos servidores (melhor criar um login so do site).
*/
SET NOCOUNT ON;
DECLARE @banco sysname = N'FiadoDigital';

IF DB_ID(@banco) IS NULL
BEGIN
    RAISERROR(N'O banco %s nao existe neste servidor.', 16, 1, @banco);
    RETURN;
END;

DECLARE @sql nvarchar(max) = N'
SELECT l.name AS [login],
    N''IF SUSER_ID(N'' + QUOTENAME(l.name, '''''''') + N'') IS NULL CREATE LOGIN '' + QUOTENAME(l.name)
    + N'' WITH PASSWORD = '' + CONVERT(nvarchar(max), l.password_hash, 1) + N'' HASHED, SID = '' + CONVERT(nvarchar(200), l.sid, 1)
    + N'', CHECK_POLICY = OFF, CHECK_EXPIRATION = OFF;''
    + N'' ELSE IF SUSER_SID(N'' + QUOTENAME(l.name, '''''''') + N'') <> '' + CONVERT(nvarchar(200), l.sid, 1)
    + N'' RAISERROR(N''''Este login ja existe com outro SID: o usuario do banco ficaria orfao.'''', 16, 1);'' AS comando,
    STUFF((SELECT N'', '' + r.name FROM sys.server_role_members m JOIN sys.server_principals r ON r.principal_id = m.role_principal_id
           WHERE m.member_principal_id = l.principal_id FOR XML PATH('''')), 1, 2, N'''') AS perfis_de_servidor_nao_copiados
FROM ' + QUOTENAME(@banco) + N'.sys.database_principals u
JOIN sys.sql_logins l ON l.sid = u.sid
WHERE l.sid <> 0x01 AND l.name NOT LIKE N''##%''
ORDER BY l.name;';
EXEC sys.sp_executesql @sql;
