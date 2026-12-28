/* Adds the Drift Tusker Den entry portal (1009292) to realm_portal_recall_allowlist.

   A persisted config_properties_string row wins over the code default, so a shard that already has this
   key would never see the new default. This APPENDS 1009292 to whatever the row holds, rather than
   replacing it or moving only rows still on the old default, so entries an operator added are kept.

   The first statement moves rows still on the previous default; the ConfigDefaults snapshot test reads that
   literal statement. The second appends to any other list.

   An empty value is left alone: it is how an operator turns every exemption off.

   Re-running is a no-op (the row already lists 1009292), and so is a shard with no row for the key. */

UPDATE `config_properties_string` SET `value` = '23032,1001007,1008466,1008467,1009292' WHERE `key` = 'realm_portal_recall_allowlist' AND `value` = '23032,1001007,1008466,1008467';

UPDATE `config_properties_string` SET `value` = CONCAT(`value`, ',1009292')
 WHERE `key` = 'realm_portal_recall_allowlist'
   AND TRIM(`value`) <> ''
   AND FIND_IN_SET('1009292', REPLACE(`value`, ' ', '')) = 0;
