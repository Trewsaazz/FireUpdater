-- Names, code and comments typed over a WIN1252 connection. Firebird 2.0 stored those bytes as they came, so the
-- system tables, and one UNICODE_FSS column, hold text that is not valid UTF-8.
create exception e_ano 'Año no válido';
create table factura (id integer not null primary key, texto varchar(30), fss varchar(60) character set unicode_fss,
    nota blob sub_type text character set unicode_fss);
comment on table factura is 'Facturación española';
set term ^;
create trigger tr_factura for factura active before insert as
begin
    /* año de la factura */
    if (new.id is null) then exception e_ano;
end^
create procedure p_saludo returns (s varchar(20)) as
begin
    s = 'señor';
    suspend;
end^
set term ;^
insert into factura (id, texto) values (1, 'añadido');
commit;
