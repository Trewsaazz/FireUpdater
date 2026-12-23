-- names: none
-- Accents in every kind of name, stored in WIN1252 by a program that did not say so. Firebird's own repair cannot
-- restore this one. One comment is UTF-8 already and must stay as it is.
create domain "Código" as varchar(10) default 'ñ' check (value <> 'é');
create role "Dueño"; create generator "Señal"; set generator "Señal" to 41; create exception "Daño" 'Está mal';
create table "País" ("Código" "Código" not null, "Año" integer not null, "Área" integer, constraint "Llavé" primary key ("Código", "Año"), constraint "Único" unique ("Área"));
create table "Compañía" (id integer not null primary key, "País" varchar(10), "Año" integer not null, "Doble" computed by ("Año" * 2), txt blob sub_type text,
  constraint "FK_País" foreign key ("País", "Año") references "País" ("Código", "Año") on delete cascade on update cascade, constraint "Edad_mínima" check ("Año" > 1900 and "País" <> 'Ñ'));
create table plain (id integer not null primary key, a integer not null unique, "ñ" integer check ("ñ" > 0));
create table child (id integer not null primary key, p integer references plain (id) on delete set null);
create index "Índice" on "Compañía" ("Año"); create descending index ix_c on "Compañía" computed by ("Año" + 1);
create view "Españoles" ("Añada") as select "Año" from "Compañía" where "Año" > 1950 with check option;
create view v2 as select c."Año", p."Área" from "Compañía" c join "País" p on p."Código" = c."País" where p."Código" <> 'ñ';
commit;
set term ^;
create procedure "Mañana" ("Día" integer) returns ("Señor" integer) as declare variable "ñ" integer; begin select "Año" from "Compañía" where id = :"Día" into :"Señor"; "Señor" = "Señor" + gen_id("Señal", 1); if ("Señor" < 0) then exception "Daño"; suspend; end^
create procedure q returns (r integer, s varchar(20)) as begin s = 'mañana'; for select "Señor" from "Mañana"(1) into r do suspend; end^
create trigger "Tríg" for "Compañía" before insert as begin if (new."Año" = 1950) then exception "Daño"; if (new.id is null) then new.id = gen_id("Señal", 1); end^
set term ;^
commit;
insert into "País" values ('España', 2005, 7); insert into "País" values ('Perú', 2006, 8);
insert into "Compañía" (id, "País", "Año", txt) values (1, 'España', 2005, 'ñandú'); insert into "Compañía" (id, "País", "Año") values (2, 'Perú', 2006);
insert into plain values (1, 1, 1); insert into child values (1, 1); commit;
grant select on "País" to "Dueño"; grant update ("Año") on "Compañía" to "Peña" with grant option; grant "Dueño" to "Peña" with admin option; grant execute on procedure "Mañana" to procedure q; grant select on "Compañía" to trigger "Tríg";
comment on column plain.id is 'already right: Ã±';
comment on database is 'ñ base'; comment on table "País" is 'Países'; comment on column "País"."Área" is 'área'; comment on generator "Señal" is 'señal'; comment on role "Dueño" is 'dueño'; comment on index "Índice" is 'índice'; commit;
-- 28 letters fit once corrected, but the name of the engine's own security class for the table does not.
create table "Descripción_del_año_y_la_edi" (id integer); grant select on "Descripción_del_año_y_la_edi" to "Dueño"; commit;
